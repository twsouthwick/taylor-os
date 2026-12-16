import { getAccessToken } from "../accounts.mjs";

const GRAPH_ROOT = "https://graph.microsoft.com/v1.0";
const MAX_ATTEMPTS = 3;

function graphError(status, body) {
    const message = body?.error?.message ?? body?.error ?? `HTTP ${status}`;
    return new Error(`Microsoft Graph request failed: ${message}`);
}

async function parseBody(response) {
    const text = await response.text();
    if (!text) {
        return null;
    }
    try {
        return JSON.parse(text);
    } catch {
        return text;
    }
}

function retryDelay(response, attempt) {
    const retryAfter = Number(response.headers.get("retry-after"));
    return Number.isFinite(retryAfter) && retryAfter > 0
        ? retryAfter * 1000
        : 500 * 2 ** attempt;
}

function sleep(milliseconds) {
    return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

/** @param {{id: string, alias: string}} account @param {string} path @param {RequestInit} [options] */
export async function graphRequest(account, path, options = {}) {
    return graphRequestWithToken(() => getAccessToken(account), path, options);
}

/** @param {() => Promise<string>} acquireToken @param {string} path @param {RequestInit} [options] */
export async function graphRequestWithToken(acquireToken, path, options = {}) {
    const method = String(options.method ?? "GET").toUpperCase();
    const canRetry = method === "GET" || method === "HEAD";
    for (let attempt = 0; attempt < MAX_ATTEMPTS; attempt += 1) {
        const accessToken = await acquireToken();
        const headers = new Headers(options.headers);
        headers.set("Authorization", `Bearer ${accessToken}`);
        if (!headers.has("Accept")) headers.set("Accept", "application/json");
        if (options.body && !headers.has("Content-Type")) headers.set("Content-Type", "application/json");
        const response = await fetch(`${GRAPH_ROOT}${path}`, { ...options, headers });
        const body = await parseBody(response);
        if (response.ok) {
            return body;
        }
        if (
            canRetry &&
            attempt < MAX_ATTEMPTS - 1 &&
            (response.status === 429 || response.status >= 500)
        ) {
            await sleep(retryDelay(response, attempt));
            continue;
        }
        throw graphError(response.status, body);
    }
    throw new Error("Microsoft Graph request retry limit was exceeded.");
}

export async function graphBatch(account, requests, request = graphRequest) {
    if (requests.length > 20) {
        throw new Error("Microsoft Graph batches cannot contain more than 20 requests.");
    }
    const body = await request(account, "/$batch", {
        method: "POST",
        body: JSON.stringify({ requests }),
    });
    return body.responses;
}

export async function graphBatchWithRetry(account, requests, request = graphRequest) {
    let pending = [...requests];
    const completed = new Map();

    for (let attempt = 0; attempt < MAX_ATTEMPTS && pending.length > 0; attempt += 1) {
        let responses;
        try {
            responses = await graphBatch(account, pending, request);
        } catch (error) {
            const message = error instanceof Error ? error.message : String(error);
            for (const request of pending) {
                completed.set(String(request.id), {
                    id: request.id,
                    status: 0,
                    outcome: "unknown",
                    body: {
                        error: {
                            message: `Outcome is unknown because the Graph batch did not complete: ${message}`,
                        },
                    },
                });
            }
            break;
        }
        const responsesById = new Map(
            responses.map((response) => [String(response.id), response]),
        );
        const retry = [];
        let waitMilliseconds = 0;

        for (const request of pending) {
            const response = responsesById.get(String(request.id));
            const retryable = response?.status === 429;
            if (retryable && attempt < MAX_ATTEMPTS - 1) {
                retry.push(request);
                const retryAfter = Number(
                    response?.headers?.["Retry-After"] ??
                        response?.headers?.["retry-after"],
                );
                waitMilliseconds = Math.max(
                    waitMilliseconds,
                    Number.isFinite(retryAfter) && retryAfter > 0
                        ? retryAfter * 1000
                        : 500 * 2 ** attempt,
                );
                continue;
            }
            completed.set(
                String(request.id),
                response ?? {
                    id: request.id,
                    status: 0,
                    outcome: "unknown",
                    body: { error: { message: "Graph omitted the batch response." } },
                },
            );
        }

        pending = retry;
        if (pending.length > 0) {
            await sleep(waitMilliseconds);
        }
    }

    return requests.map((request) => completed.get(String(request.id)));
}

export function chunks(values, size = 20) {
    const result = [];
    for (let index = 0; index < values.length; index += size) {
        result.push(values.slice(index, index + size));
    }
    return result;
}

export function messageSummary(message) {
    return {
        id: message.id,
        conversationId: message.conversationId ?? null,
        subject: message.subject ?? "(no subject)",
        from: message.from?.emailAddress?.address ?? null,
        receivedDateTime: message.receivedDateTime ?? null,
        isRead: message.isRead ?? null,
        importance: message.importance ?? null,
        bodyPreview: message.bodyPreview ?? null,
        parentFolderId: message.parentFolderId ?? null,
        hasAttachments: message.hasAttachments ?? null,
    };
}

import {
    createHmac,
    randomBytes,
    timingSafeEqual,
} from "node:crypto";

const CURSOR_TTL_MS = 30 * 60 * 1000;

/** @typedef {import("./email-provider.mjs").PersonalAccount} PersonalAccount */
/** @typedef {{nextLink: string, kind: string, mailboxAlias: string, accountId: string, expiresAt: number}} CursorPayload */

/** @param {CursorPayload} value */
function encodeJson(value) {
    return Buffer.from(JSON.stringify(value), "utf8").toString("base64url");
}

/** @param {string} value @returns {CursorPayload} */
function decodeJson(value) {
    return JSON.parse(Buffer.from(value, "base64url").toString("utf8"));
}

export function createCursorCodec(secret = randomBytes(32)) {
    /** @param {string} payload */
    function sign(payload) {
        return createHmac("sha256", secret).update(payload).digest("base64url");
    }

    return {
        /** @param {string|null|undefined} nextLink @param {string} kind @param {PersonalAccount} account */
        encode(nextLink, kind, account) {
            if (!nextLink) {
                return null;
            }
            const payload = encodeJson({
                nextLink,
                kind,
                mailboxAlias: account.alias,
                accountId: account.id,
                expiresAt: Date.now() + CURSOR_TTL_MS,
            });
            return `${payload}.${sign(payload)}`;
        },

        /** @param {string} cursor @param {string} expectedKind @param {PersonalAccount} account */
        decode(cursor, expectedKind, account) {
            const [payload, suppliedSignature, extra] = String(cursor).split(".");
            if (!payload || !suppliedSignature || extra !== undefined) {
                throw new Error("The pagination cursor is invalid.");
            }
            const expectedSignature = sign(payload);
            const supplied = Buffer.from(suppliedSignature, "base64url");
            const expected = Buffer.from(expectedSignature, "base64url");
            if (
                supplied.length !== expected.length ||
                !timingSafeEqual(supplied, expected)
            ) {
                throw new Error("The pagination cursor is invalid.");
            }

            const decoded = decodeJson(payload);
            if (decoded.expiresAt <= Date.now()) {
                throw new Error("The pagination cursor has expired.");
            }
            if (
                decoded.kind !== expectedKind ||
                decoded.mailboxAlias !== account.alias ||
                decoded.accountId !== account.id
            ) {
                throw new Error(
                    "The pagination cursor does not belong to this tool and selected mailbox.",
                );
            }

            const url = new URL(decoded.nextLink);
            if (
                url.protocol !== "https:" ||
                url.hostname !== "graph.microsoft.com" ||
                !url.pathname.startsWith("/v1.0/me/")
            ) {
                throw new Error("The pagination cursor contains an unsafe Graph URL.");
            }
            return `${url.pathname.slice("/v1.0".length)}${url.search}`;
        },
    };
}

const reconnectModal = document.getElementById("components-reconnect-modal");
const retryButton = document.getElementById("components-reconnect-button");
const resumeButton = document.getElementById("components-resume-button");
const recoveryInterval = 10_000;
const healthUrl = new URL("health", document.baseURI);

let recovery;
let timer;
let busy = false;
let reloading = false;

reconnectModal.addEventListener("components-reconnect-state-changed", ({ detail: { state } }) => {
    switch (state) {
        case "show":
            stopRecovery();
            if (!reconnectModal.open) {
                reconnectModal.showModal();
            }
            break;
        case "hide":
            stopRecovery();
            reconnectModal.close();
            break;
        case "failed":
        case "rejected":
            recovery = { reloadOnly: state === "rejected" };
            void recover();
            break;
        case "paused":
        case "resume-failed":
            stopRecovery();
            break;
    }
});

retryButton.addEventListener("click", recover);
resumeButton.addEventListener("click", resume);
document.addEventListener("visibilitychange", () => {
    clearTimeout(timer);
    if (document.visibilityState === "visible") {
        void recover();
    }
});

Blazor.start({ circuit: { reconnectionOptions: { maxRetries: 3, retryIntervalMilliseconds: 3000 } } })
    .catch(error => console.error("Could not start the dashboard.", error));

function stopRecovery() {
    recovery = undefined;
    clearTimeout(timer);
}

function scheduleRecovery() {
    if (recovery && !reloading && document.visibilityState === "visible") {
        timer = setTimeout(recover, recoveryInterval);
    }
}

async function isServerReady() {
    try {
        const response = await fetch(healthUrl, {
            cache: "no-store",
            credentials: "omit",
            mode: "same-origin",
            redirect: "error",
            signal: AbortSignal.timeout(5000),
        });
        return response.status === 200 && await response.text() === "Healthy";
    } catch {
        return false;
    }
}

async function recover() {
    if (!recovery || busy || reloading || document.visibilityState !== "visible") {
        return;
    }

    clearTimeout(timer);
    const attempt = recovery;
    busy = retryButton.disabled = true;
    try {
        if (!await isServerReady() || recovery !== attempt || document.visibilityState !== "visible") {
            return;
        }

        if (!attempt.reloadOnly) {
            try {
                if (await Blazor.reconnect() || await Blazor.resumeCircuit()) {
                    stopRecovery();
                    reconnectModal.close();
                    return;
                }
                attempt.reloadOnly = true;
            } catch (error) {
                // A stale sign-in can fail negotiation rather than reject the circuit explicitly.
                console.warn("Could not recover the dashboard circuit.", error);
            }

            // Readiness may have changed during negotiation. Don't navigate into an outage.
            if (recovery !== attempt || !await isServerReady()) {
                return;
            }
        }

        if (recovery === attempt && document.visibilityState === "visible") {
            reloading = true;
            location.reload();
        }
    } finally {
        busy = retryButton.disabled = false;
        scheduleRecovery();
    }
}

async function resume() {
    if (busy || reloading) {
        return;
    }

    busy = resumeButton.disabled = true;
    try {
        if (await Blazor.resumeCircuit()) {
            reconnectModal.close();
        } else {
            reconnectModal.classList.remove("components-reconnect-paused", "components-reconnect-resume-failed");
            reconnectModal.classList.add("components-reconnect-rejected");
            recovery = { reloadOnly: true };
        }
    } catch (error) {
        console.warn("Could not resume the dashboard circuit.", error);
        reconnectModal.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
    } finally {
        busy = resumeButton.disabled = false;
        void recover();
    }
}

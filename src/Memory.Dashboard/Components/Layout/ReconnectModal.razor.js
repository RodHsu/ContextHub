// Set up event handlers
const reconnectModal = document.getElementById("components-reconnect-modal");
reconnectModal.addEventListener("components-reconnect-state-changed", handleReconnectStateChanged);

const retryButton = document.getElementById("components-reconnect-button");
retryButton.addEventListener("click", retry);

const resumeButton = document.getElementById("components-resume-button");
resumeButton.addEventListener("click", resume);

let recoveryTimerHandle = 0;
let recoveryInProgress = false;

function clearRecoveryTimer() {
    if (recoveryTimerHandle !== 0) {
        window.clearTimeout(recoveryTimerHandle);
        recoveryTimerHandle = 0;
    }
}

function scheduleRecovery(action) {
    clearRecoveryTimer();
    recoveryTimerHandle = window.setTimeout(() => {
        recoveryTimerHandle = 0;
        void action();
    }, 3000);
}

function handleReconnectStateChanged(event) {
    document.removeEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    clearRecoveryTimer();

    if (event.detail.state === "show") {
        reconnectModal.showModal();
    } else if (event.detail.state === "hide") {
        reconnectModal.close();
    } else if (event.detail.state === "failed") {
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
        if (document.visibilityState === "visible") {
            void retry();
        } else {
            scheduleRecovery(retry);
        }
    } else if (event.detail.state === "rejected") {
        location.reload();
    }
}

async function retry() {
    if (recoveryInProgress) {
        return;
    }
    recoveryInProgress = true;
    document.removeEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    clearRecoveryTimer();

    try {
        // Reconnect will asynchronously return:
        // - true to mean success
        // - false to mean we reached the server, but it rejected the connection (e.g., unknown circuit ID)
        // - exception to mean we didn't reach the server (this can be sync or async)
        const successful = await Blazor.reconnect();
        if (!successful) {
            // We have been able to reach the server, but the circuit is no longer available.
            // We'll reload the page so the user can continue using the app as quickly as possible.
            const resumeSuccessful = await Blazor.resumeCircuit();
            if (!resumeSuccessful) {
                location.reload();
            } else {
                reconnectModal.close();
            }
        } else {
            reconnectModal.close();
        }
    } catch {
        // Keep the document and its circuit while the server is unreachable.
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
        scheduleRecovery(retry);
    } finally {
        recoveryInProgress = false;
    }
}

async function resume() {
    if (recoveryInProgress) {
        return;
    }
    recoveryInProgress = true;
    clearRecoveryTimer();
    try {
        const successful = await Blazor.resumeCircuit();
        if (!successful) {
            location.reload();
        } else {
            reconnectModal.close();
        }
    } catch {
        reconnectModal.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
        scheduleRecovery(resume);
    } finally {
        recoveryInProgress = false;
    }
}

async function retryWhenDocumentBecomesVisible() {
    if (document.visibilityState === "visible") {
        await retry();
    }
}

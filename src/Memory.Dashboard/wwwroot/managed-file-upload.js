const hashSliceBytes = 1024 * 1024;
const admissionPath = "/files/uploads/admit";
const terminalHttpStatus = new Set([400, 401, 403, 404, 410, 413]);
let hashScript;

class UploadHttpError extends Error {
    constructor(status, admissionConsumed = false) {
        super("Managed file upload request failed.");
        this.status = status;
        this.admissionConsumed = admissionConsumed;
    }
}

function loadHash() {
    if (globalThis.sha256?.create) return Promise.resolve(globalThis.sha256);
    if (!hashScript) {
        hashScript = new Promise((resolve, reject) => {
            const script = document.createElement("script");
            script.src = "/vendor/js-sha256/sha256.js";
            script.onload = () => globalThis.sha256?.create ? resolve(globalThis.sha256) : reject(new Error("SHA-256 unavailable."));
            script.onerror = () => {
                script.remove();
                reject(new Error("SHA-256 unavailable."));
            };
            document.head.append(script);
        }).catch(error => {
            hashScript = undefined;
            throw error;
        });
    }

    return hashScript;
}

function wait(milliseconds, signal) {
    signal.throwIfAborted();
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            signal.removeEventListener("abort", abort);
            resolve();
        }, milliseconds);
        const abort = () => {
            clearTimeout(timer);
            reject(signal.reason);
        };
        signal.addEventListener("abort", abort, { once: true });
    });
}

async function hashBlob(blob, signal) {
    const sha256 = await loadHash();
    const hash = sha256.create();
    for (let start = 0; start < blob.size; start += hashSliceBytes) {
        signal.throwIfAborted();
        const slice = blob.slice(start, start + hashSliceBytes);
        hash.update(await slice.arrayBuffer());
        // Let the browser paint the progress state and process changes to the selected scope.
        await wait(0, signal);
    }
    return hash.hex();
}

async function send(path, token, signal, options, expectedStatus) {
    const response = await fetch(path, {
        ...options,
        credentials: "same-origin",
        redirect: "error",
        cache: "no-store",
        signal,
        headers: {
            "Accept": "application/json",
            "RequestVerificationToken": token,
            ...options.headers
        }
    });
    if (!response.ok || (expectedStatus !== undefined && response.status !== expectedStatus)) {
        const admissionFailure = path === admissionPath && response.status === 409
            ? await response.json().catch(() => undefined)
            : undefined;
        throw new UploadHttpError(response.status, admissionFailure?.code === "UploadAdmissionConsumed");
    }
    return response.json();
}

function ticketHeaders(attempt) {
    return {
        "X-Upload-Ticket": attempt.ticket,
        "X-Upload-Revision": String(attempt.revision)
    };
}

function positiveInteger(value) {
    return Number.isSafeInteger(value) && value > 0;
}

export function attach(form) {
    if (!form?.isConnected) return;

    const t = (zh, en) => form.lang === "en" ? en : zh;
    const outcomeMessages = {
        Created: t("上傳完成。請刷新清單查看檔案。", "Upload complete. Refresh the list to see the file."),
        ExactDuplicate: t("已存在相同檔案。請刷新清單查看既有版本。", "An identical file already exists. Refresh the list to see the existing version."),
        RequiresSemanticPurposeDecision: t("系統已有相同內容。請先檢視既有檔案並確認是否需要建立另一個檔案。", "An existing file has the same content. Review it before deciding whether to create another file."),
        PossibleExistingFile: t("已有同名檔案。請刷新清單後選取要新增版本的檔案。", "A file already has this name. Refresh the list and select the file to add a version.")
    };

    const scope = new AbortController();
    const signal = scope.signal;
    const observer = new MutationObserver(() => {
        if (form.isConnected) return;
        scope.abort();
        observer.disconnect();
    });
    observer.observe(document.body, { childList: true, subtree: true });

    const fields = form.querySelector("[data-upload-fields]");
    const start = form.querySelector("[data-upload-start]");
    const pause = form.querySelector("[data-upload-pause]");
    const recover = form.querySelector("[data-upload-recover]");
    const reset = form.querySelector("[data-upload-reset]");
    const status = form.querySelector("[data-upload-status]");
    const progressGroup = form.querySelector("[data-upload-progress]");
    const progress = progressGroup.querySelector("progress");
    const token = form.elements.namedItem("__RequestVerificationToken")?.value;
    let attempt;
    let operation;

    function display(message, outcome) {
        status.textContent = message;
        if (outcome) status.dataset.uploadOutcome = outcome;
        else delete status.dataset.uploadOutcome;
    }

    function render() {
        if (signal.aborted || !form.isConnected) return;
        fields.disabled = Boolean(operation || attempt);
        start.disabled = !token || fields.disabled;
        pause.hidden = !operation?.canPause;
        pause.disabled = operation?.controller.signal.aborted === true;
        recover.hidden = Boolean(operation) || Boolean(attempt?.admissionConsumed) ||
            !(attempt?.ticket || attempt?.admissionUnconfirmed);
        recover.textContent = attempt?.ticket ? t("繼續上傳", "Continue upload") : t("核對上傳請求", "Check upload request");
        reset.hidden = Boolean(operation) || !attempt;
        reset.textContent = attempt?.ticket ? t("取消上傳", "Cancel upload") : t("清除本機紀錄", "Clear local record");
    }

    function clearAttempt() {
        attempt = undefined;
        form.reset();
        progressGroup.hidden = true;
    }

    function completeWith(result) {
        if (!Object.hasOwn(outcomeMessages, result?.outcome)) throw new Error("Unrecognized registration outcome.");
        if (result.outcome === "Created" || result.outcome === "ExactDuplicate") {
            progress.value = progress.max;
        }
        clearAttempt();
        display(outcomeMessages[result.outcome], result.outcome);
    }

    function retainFailure(error) {
        if (signal.aborted || !form.isConnected) return;

        if (attempt && !attempt.ticket && error instanceof UploadHttpError && error.admissionConsumed) {
            attempt.admissionConsumed = true;
            display(t("伺服器已受理這筆請求，票證無法恢復。清除本機紀錄後，原上傳仍可能占用配額。", "The server accepted the request, but the ticket cannot be recovered. The original upload may still count against your quota after you clear the local record."));
        } else if (error instanceof UploadHttpError && terminalHttpStatus.has(error.status) &&
            (attempt?.ticket || !attempt?.admissionUnconfirmed)) {
            clearAttempt();
            display(t("此上傳目前無法繼續。請確認專案、檔案及權限後再試。", "The upload cannot continue. Check the project, file, and permissions, then try again."));
        } else if (attempt?.ticket) {
            display(t("上傳暫停。選擇「繼續上傳」可先核對伺服器已接收的資料。", "Upload paused. Choose Continue upload to check what the server received."));
        } else if (attempt?.admissionSent) {
            attempt.admissionUnconfirmed = true;
            display(t("尚未確認是否已開始上傳。選擇「核對上傳請求」可用原請求重查。", "Upload admission is unconfirmed. Choose Check upload request to recheck the original request."));
        } else {
            attempt = undefined;
            progressGroup.hidden = true;
            display(t("目前無法準備檔案上傳，請重試。", "Could not prepare the file upload. Try again."));
        }
    }

    async function run(action, canPause = true) {
        if (operation || signal.aborted) return;
        const current = new AbortController();
        operation = { controller: current, canPause };
        render();
        try {
            await action(AbortSignal.any([signal, current.signal]));
        } catch (error) {
            if (current.signal.aborted && !signal.aborted && !attempt?.admissionSent) {
                clearAttempt();
                display(t("已停止準備檔案上傳。", "Upload preparation stopped."));
            } else {
                retainFailure(error);
            }
        } finally {
            operation = undefined;
            render();
        }
    }

    async function sendChunks(signal) {
        const upload = attempt;
        while (upload.offset < upload.file.size) {
            signal.throwIfAborted();
            const startOffset = upload.offset;
            const chunk = upload.file.slice(startOffset, startOffset + upload.chunkBytes);
            const digest = await hashBlob(chunk, signal);

            const committedAfterChunk = startOffset + chunk.size;
            if (committedAfterChunk > Math.max(upload.chunkBytes, upload.maxBytesPerSecond)) {
                const elapsed = performance.now() - upload.admittedAt;
                const delay = (committedAfterChunk / upload.maxBytesPerSecond) * 1000 - elapsed;
                if (delay > 0) await wait(delay, signal);
            }
            const result = await send(
                "/files/uploads/chunks/" + Math.floor(startOffset / upload.chunkBytes), token, signal, {
                    method: "PUT",
                    body: chunk,
                    headers: {
                        ...ticketHeaders(upload),
                        "Content-Type": "application/octet-stream",
                        "X-Content-SHA256": digest
                    }
                });
            if (!positiveInteger(result?.revision) || result.revision < upload.revision || result.bytesTransferred !== chunk.size) {
                throw new Error("Invalid committed chunk receipt.");
            }
            upload.revision = result.revision;
            upload.offset += chunk.size;
            progress.value = upload.offset;
        }

        display(t("正在確認並登錄檔案。", "Confirming and registering the file."));
        const completed = await send("/files/uploads/complete", token, signal, {
            method: "POST",
            headers: ticketHeaders(upload)
        });
        completeWith(completed);
    }

    async function admit(signal) {
        const upload = attempt;
        progressGroup.hidden = false;
        progress.removeAttribute("value");
        if (!upload.plaintextSha256) {
            display(t("正在計算檔案雜湊。", "Calculating the file hash."));
            upload.plaintextSha256 = await hashBlob(upload.file, signal);
        }
        display(t("正在確認上傳條件。", "Checking upload requirements."));
        upload.admissionSent = true;

        const result = await send(admissionPath, token, signal, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
                projectId: upload.projectId,
                fileName: upload.fileName,
                contentType: upload.file.type || "application/octet-stream",
                purpose: upload.purpose,
                plaintextSha256: upload.plaintextSha256,
                plaintextLength: upload.file.size,
                requestId: upload.requestId,
                intent: upload.intent,
                existingFileId: upload.existingFileId
            })
        });

        if (result?.outcome !== "UploadRequired") {
            completeWith(result);
            return;
        }
        if (typeof result.ticket !== "string" || !result.ticket || !positiveInteger(result.chunkBytes) ||
            result.chunkBytes > 16 * hashSliceBytes || !positiveInteger(result.maxBytesPerSecond) ||
            !positiveInteger(result.revision)) {
            throw new Error("Invalid upload admission receipt.");
        }

        upload.ticket = result.ticket;
        upload.chunkBytes = result.chunkBytes;
        upload.maxBytesPerSecond = result.maxBytesPerSecond;
        upload.revision = result.revision;
        upload.admittedAt = performance.now();
        progress.max = upload.file.size;
        progress.value = 0;
        display(t("正在上傳檔案。", "Uploading file."));
        await sendChunks(signal);
    }

    async function resume(signal) {
        const upload = attempt;
        display(t("正在核對已接收的資料。", "Checking data received by the server."));
        const result = await send("/files/uploads/status", token, signal, {
            method: "POST",
            headers: { "X-Upload-Ticket": upload.ticket }
        });
        const used = result?.usedBytes;
        if (!positiveInteger(result?.revision) || result.revision < upload.revision ||
            result.totalBytes !== upload.file.size || !Number.isSafeInteger(used) || used < upload.offset ||
            used > upload.file.size || (used !== upload.file.size && used % upload.chunkBytes !== 0) ||
            (result.state !== "Active" && result.state !== "Completed") ||
            (result.state === "Completed" && used !== upload.file.size)) {
            throw new Error("Invalid upload recovery receipt.");
        }

        upload.revision = result.revision;
        upload.offset = used;
        progress.max = upload.file.size;
        progress.value = used;
        display(t("正在上傳檔案。", "Uploading file."));
        await sendChunks(signal);
    }

    async function cancel(signal) {
        display(t("正在取消上傳。", "Canceling upload."));
        try {
            const result = await send("/files/uploads/cancel", token, signal, {
                method: "POST",
                headers: { "X-Upload-Ticket": attempt.ticket }
            }, 200);
            if (result?.state !== "Revoked") throw new Error("Invalid upload cancellation receipt.");
            clearAttempt();
            display(t("已取消上傳。", "Upload canceled."));
        } catch (error) {
            if (signal.aborted || !form.isConnected) return;
            if (error instanceof UploadHttpError && error.status === 409) {
                display(t("檔案已傳送完畢。請選擇「繼續上傳」確認登錄結果。", "File transfer finished. Choose Continue upload to verify registration."));
            } else if (error instanceof UploadHttpError && error.status === 404) {
                clearAttempt();
                display(t("這筆上傳目前無法取消或恢復。遠端狀態未確認，可重新選檔開始另一筆上傳。", "This upload cannot be canceled or resumed. Its status is unconfirmed. Select a file to start a new upload."));
            } else {
                display(t("尚未確認是否已取消。請重試「取消上傳」。", "Cancellation is unconfirmed. Choose Cancel upload to try again."));
            }
        }
    }

    form.addEventListener("submit", event => {
        event.preventDefault();
        if (operation || attempt || !token) return;

        const file = form.elements.namedItem("UploadFile").files[0];
        const purpose = form.elements.namedItem("Purpose").value.trim();
        const intent = form.elements.namedItem("Intent").value;
        const append = intent === "CreateNewVersion";
        const existingFileId = append ? form.dataset.appendFileId : null;
        const fileName = append ? form.dataset.appendFileName : file?.name;
        const projectId = form.dataset.projectId;
        if (!file || !positiveInteger(file.size) || !purpose || !fileName || !projectId ||
            (!append && intent !== "CreateNewFile") || (append && !existingFileId)) {
            display(t("請選擇有效檔案並填寫上傳用途。", "Select a valid file and enter an upload purpose."));
            return;
        }

        const requestId = Array.from(crypto.getRandomValues(new Uint8Array(16)),
            value => value.toString(16).padStart(2, "0")).join("");
        attempt = { file, fileName, purpose, projectId, existingFileId, intent, requestId, offset: 0 };
        void run(admit);
    }, { signal });
    pause.addEventListener("click", () => {
        if (!operation?.canPause) return;
        operation.controller.abort();
        render();
    }, { signal });
    recover.addEventListener("click", () => {
        if (attempt?.ticket) void run(resume);
        else if (attempt?.admissionUnconfirmed && !attempt.admissionConsumed) void run(admit);
    }, { signal });
    reset.addEventListener("click", () => {
        if (operation) return;
        if (attempt?.ticket) {
            void run(cancel, false);
            return;
        }
        clearAttempt();
        display("");
        render();
    }, { signal });
    render();
}

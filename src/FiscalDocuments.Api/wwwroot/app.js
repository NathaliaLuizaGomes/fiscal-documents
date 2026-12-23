(() => {
    "use strict";

    const maximumXmlBytes = 5 * 1024 * 1024;
    const uploadPath = "/api/v1/fiscal-documents";
    const apiKeyInput = document.querySelector("#api-key");
    const clearCredentialButton = document.querySelector("#clear-credential");
    const uploadForm = document.querySelector("#upload-form");
    const fileInput = document.querySelector("#file-input");
    const dropZone = document.querySelector("#drop-zone");
    const fileName = document.querySelector("#file-name");
    const fileSize = document.querySelector("#file-size");
    const removeFileButton = document.querySelector("#remove-file");
    const submitButton = document.querySelector("#submit-upload");
    const busyIndicator = document.querySelector("#busy-indicator");
    const requestStatus = document.querySelector("#request-status");
    const resultPanel = document.querySelector("#result-panel");
    const resultTitle = document.querySelector("#result-title");
    const resultDetails = document.querySelector("#result-details");
    const asyncMessage = document.querySelector("#async-message");
    const problemMeta = document.querySelector("#problem-meta");
    const refreshDetailsButton = document.querySelector("#refresh-details");
    const newUploadButton = document.querySelector("#new-upload");

    let selectedFile = null;
    let currentDocumentId = null;
    let isBusy = false;

    function setStatus(message, state = "info") {
        requestStatus.textContent = message;
        requestStatus.dataset.state = state;
    }

    function setBusy(busy) {
        isBusy = busy;
        submitButton.disabled = busy || !selectedFile || selectedFile.size > maximumXmlBytes;
        submitButton.textContent = busy ? "Aguarde..." : "Processar documento";
        busyIndicator.hidden = !busy;
        apiKeyInput.disabled = busy;
        clearCredentialButton.disabled = busy;
        fileInput.disabled = busy;
        dropZone.disabled = busy;
        removeFileButton.disabled = busy;
        refreshDetailsButton.disabled = busy;
        newUploadButton.disabled = busy;
    }

    function formatBytes(bytes) {
        if (bytes < 1024) {
            return `${bytes} bytes`;
        }

        return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`;
    }

    function updateSelectedFile(file) {
        clearResult();
        selectedFile = file ?? null;
        fileName.textContent = selectedFile?.name ?? "Nenhum arquivo selecionado";
        fileSize.textContent = selectedFile ? formatBytes(selectedFile.size) : "";
        removeFileButton.hidden = !selectedFile;
        submitButton.disabled = isBusy || !selectedFile || selectedFile.size > maximumXmlBytes;

        if (!selectedFile) {
            setStatus(
                apiKeyInput.value.trim()
                    ? "Selecione um arquivo XML para continuar."
                    : "Informe a API Key e selecione um arquivo para começar.");
            return;
        }

        if (selectedFile.size > maximumXmlBytes) {
            setStatus("O arquivo excede o limite de 5 MiB.", "error");
            return;
        }

        setStatus("Arquivo selecionado. A API fará a validação definitiva.", "success");
    }

    function clearResult() {
        currentDocumentId = null;
        resultPanel.hidden = true;
        resultTitle.textContent = "Resultado da requisição";
        resultDetails.replaceChildren();
        asyncMessage.textContent = "";
        problemMeta.textContent = "";
        problemMeta.hidden = true;
        refreshDetailsButton.hidden = true;
        newUploadButton.hidden = true;
    }

    function appendDetail(label, value) {
        const term = document.createElement("dt");
        term.textContent = label;
        const description = document.createElement("dd");
        description.textContent = value;
        resultDetails.append(term, description);
    }

    function showIngestionResult(documentId, wasAlreadyPresent) {
        resultPanel.hidden = false;
        resultTitle.textContent = wasAlreadyPresent
            ? "Reenvio idempotente reconhecido"
            : "Documento recebido";
        resultDetails.replaceChildren();
        appendDetail("Identificador", documentId);
        appendDetail("Tipo fiscal", "Consultando documento...");
        asyncMessage.textContent =
            "A ingestão foi registrada. O resumo é processado de forma assíncrona e pode ainda não estar disponível.";
        problemMeta.textContent = "";
        problemMeta.hidden = true;
        refreshDetailsButton.hidden = false;
        newUploadButton.hidden = false;
    }

    function getUploadUrl() {
        const url = new URL(uploadPath, window.location.origin);
        if (url.origin !== window.location.origin || url.pathname !== uploadPath) {
            throw new Error("A rota de ingestão não é same-origin.");
        }

        return url;
    }

    function getDetailsUrl(documentId) {
        if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(documentId)) {
            throw new Error("O identificador do documento não é válido.");
        }

        const expectedPath = `${uploadPath}/${documentId}`;
        const url = new URL(expectedPath, window.location.origin);
        if (url.origin !== window.location.origin || url.pathname !== expectedPath) {
            throw new Error("A rota de consulta não é same-origin.");
        }

        return url;
    }

    async function readJsonResponse(response) {
        const mediaType = response.headers.get("content-type") ?? "";
        if (!mediaType.toLowerCase().includes("json")) {
            return null;
        }

        try {
            return await response.json();
        } catch {
            return null;
        }
    }

    function errorMessage(status, code) {
        if (status === 400) {
            if (code === "unsupported_document_type") {
                return "O perfil XML enviado não é suportado.";
            }

            if (code === "invalid_xml" || code === "empty_document") {
                return "O XML está vazio ou inválido.";
            }

            return "A requisição ou o XML não foi aceito. Confira o arquivo e tente novamente.";
        }

        if (status === 401) {
            return "API Key ausente ou inválida. Confira a credencial informada.";
        }

        if (status === 403) {
            return "A API Key não tem autorização para esta operação.";
        }

        if (status === 409) {
            return "Já existe um documento com a mesma identidade fiscal e conteúdo diferente.";
        }

        if (status === 413) {
            return "O envio excede o limite permitido. O XML pode ter no máximo 5 MiB.";
        }

        if (status === 415) {
            return "A API não aceitou o formato HTTP do envio. Tente novamente pela interface.";
        }

        if (status === 500) {
            return "A API encontrou uma falha interna. Use o TraceId ao comunicar o problema.";
        }

        return `Não foi possível concluir a operação (HTTP ${status}).`;
    }

    function showProblemMetadata(problem) {
        const values = [];
        if (typeof problem?.code === "string" && problem.code.length > 0) {
            values.push(`Código: ${problem.code}`);
        }

        if (typeof problem?.traceId === "string" && problem.traceId.length > 0) {
            values.push(`TraceId: ${problem.traceId}`);
        }

        problemMeta.textContent = values.join(" · ");
        problemMeta.hidden = values.length === 0;
    }

    async function showHttpProblem(response, prefix = "") {
        const problem = await readJsonResponse(response);
        setStatus(
            `${prefix}${errorMessage(response.status, problem?.code)}`,
            "error");
        showProblemMetadata(problem);
    }

    async function loadDocumentDetails(documentId) {
        if (!apiKeyInput.value.trim()) {
            setStatus("Informe a API Key para consultar o documento.", "error");
            apiKeyInput.focus();
            return;
        }

        setStatus("Consultando os dados do documento...", "busy");
        problemMeta.hidden = true;

        try {
            const response = await fetch(getDetailsUrl(documentId), {
                method: "GET",
                headers: { "X-Api-Key": apiKeyInput.value.trim() },
                cache: "no-store",
                credentials: "omit",
                mode: "same-origin",
                redirect: "error"
            });

            if (!response.ok) {
                await showHttpProblem(response, "A ingestão foi registrada, mas ");
                return;
            }

            const details = await readJsonResponse(response);
            if (!details || typeof details !== "object") {
                setStatus(
                    "A ingestão foi registrada, mas a resposta da consulta não contém JSON válido.",
                    "error");
                return;
            }

            resultDetails.replaceChildren();
            appendDetail("Identificador", documentId);
            if (typeof details.type === "string") {
                appendDetail("Tipo fiscal", details.type);
            }

            if (typeof details.issuedAt === "string") {
                appendDetail("Data informada", details.issuedAt);
            }

            if (typeof details.stateCode === "string") {
                appendDetail("UF", details.stateCode);
            }

            setStatus("Documento consultado com sucesso.", "success");
        } catch {
            setStatus(
                "A ingestão foi registrada, mas não foi possível consultar os detalhes. Verifique a conexão e tente novamente.",
                "error");
        }
    }

    async function handleUpload(event) {
        event.preventDefault();
        if (isBusy) {
            return;
        }

        if (!apiKeyInput.value.trim()) {
            setStatus("Informe a API Key antes de enviar o documento.", "error");
            apiKeyInput.focus();
            return;
        }

        if (!selectedFile) {
            setStatus("Selecione um arquivo XML antes de continuar.", "error");
            dropZone.focus();
            return;
        }

        if (selectedFile.size > maximumXmlBytes) {
            setStatus("O arquivo excede o limite de 5 MiB.", "error");
            return;
        }

        clearResult();
        setBusy(true);
        setStatus("Enviando documento à API...", "busy");

        try {
            const formData = new FormData();
            formData.append("file", selectedFile, selectedFile.name);
            const response = await fetch(getUploadUrl(), {
                method: "POST",
                headers: { "X-Api-Key": apiKeyInput.value.trim() },
                body: formData,
                cache: "no-store",
                credentials: "omit",
                mode: "same-origin",
                redirect: "error"
            });

            if (response.status !== 200 && response.status !== 201) {
                resultPanel.hidden = false;
                resultTitle.textContent = "Envio não concluído";
                asyncMessage.textContent =
                    "A API não confirmou a ingestão. Consulte o código público e o TraceId, quando disponíveis.";
                newUploadButton.hidden = false;
                await showHttpProblem(response);
                return;
            }

            const ingestion = await readJsonResponse(response);
            if (typeof ingestion?.id !== "string"
                || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(ingestion.id)) {
                resultPanel.hidden = false;
                resultTitle.textContent = response.status === 201
                    ? "Resposta de ingestão incompleta"
                    : "Resposta de reenvio incompleta";
                asyncMessage.textContent =
                    `A API respondeu HTTP ${response.status}, mas não retornou um identificador válido para consultar o documento.`;
                setStatus("A resposta da API não contém o identificador esperado.", "error");
                newUploadButton.hidden = false;
                return;
            }

            currentDocumentId = ingestion.id;
            showIngestionResult(currentDocumentId, response.status === 200);
            await loadDocumentDetails(currentDocumentId);
        } catch {
            resultPanel.hidden = false;
            resultTitle.textContent = "Não foi possível confirmar a resposta";
            asyncMessage.textContent =
                "A conexão foi interrompida ou a resposta foi redirecionada. O estado da ingestão pode ser incerto; reenvie o mesmo arquivo para consultar o resultado idempotente.";
            newUploadButton.hidden = false;
            setStatus(
                "Falha de conexão. Um reenvio idêntico é protegido pela idempotência da API.",
                "error");
        } finally {
            setBusy(false);
        }
    }

    function resetForNewUpload() {
        if (isBusy) {
            return;
        }

        fileInput.value = "";
        updateSelectedFile(null);
        clearResult();
        dropZone.focus();
    }

    dropZone.addEventListener("click", () => fileInput.click());
    fileInput.addEventListener("change", () => updateSelectedFile(fileInput.files?.[0]));
    removeFileButton.addEventListener("click", () => {
        fileInput.value = "";
        updateSelectedFile(null);
    });

    dropZone.addEventListener("dragover", event => {
        event.preventDefault();
        if (!isBusy) {
            dropZone.classList.add("is-dragging");
        }
    });
    dropZone.addEventListener("dragleave", () => dropZone.classList.remove("is-dragging"));
    dropZone.addEventListener("drop", event => {
        event.preventDefault();
        dropZone.classList.remove("is-dragging");
        if (!isBusy) {
            const files = event.dataTransfer?.files;
            if (files && files.length > 1) {
                fileInput.value = "";
                updateSelectedFile(null);
                setStatus("Selecione somente um arquivo por envio.", "error");
                return;
            }

            updateSelectedFile(files?.[0]);
        }
    });

    apiKeyInput.addEventListener("input", () => {
        if (!isBusy && !selectedFile) {
            setStatus(apiKeyInput.value.trim()
                ? "Selecione um arquivo XML para continuar."
                : "Informe a API Key e selecione um arquivo para começar.");
        }
    });

    clearCredentialButton.addEventListener("click", () => {
        apiKeyInput.value = "";
        setStatus("API Key removida da página.", "info");
        apiKeyInput.focus();
    });

    uploadForm.addEventListener("submit", handleUpload);
    refreshDetailsButton.addEventListener("click", async () => {
        if (!currentDocumentId || isBusy) {
            return;
        }

        setBusy(true);
        try {
            await loadDocumentDetails(currentDocumentId);
        } finally {
            setBusy(false);
        }
    });
    newUploadButton.addEventListener("click", resetForNewUpload);
})();

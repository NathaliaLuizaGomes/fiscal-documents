import http from "k6/http";
import { Counter, Rate, Trend } from "k6/metrics";

const allowedHosts = new Set(["api", "localhost", "127.0.0.1", "::1", "[::1]"]);
const baseUrlValue = __ENV.BASE_URL || "http://api:8080";
const baseUrlMatch = /^http:\/\/([^/?#]+)\/?$/.exec(baseUrlValue);
const authority = baseUrlMatch?.[1] || "";
const host = authority.replace(/:\d+$/, "");
const portMatch = /:(\d+)$/.exec(authority);
const port = portMatch ? Number(portMatch[1]) : 80;

if (!baseUrlMatch
    || !allowedHosts.has(host)
    || !Number.isInteger(port)
    || port < 1
    || port > 65535
    || (host === "api" && port !== 8080)) {
  throw new Error("BASE_URL must target the local Compose API or loopback.");
}

const operationalApiKey = __ENV.OPERATIONAL_API_KEY || "";
if (!/^[A-Za-z0-9+/]{43}=$/.test(operationalApiKey)) {
  throw new Error("OPERATIONAL_API_KEY must be a Base64-encoded 32-byte key.");
}

const runId = __ENV.RUN_ID || "run-1";
if (!/^[A-Za-z0-9_-]{1,32}$/.test(runId)) {
  throw new Error("RUN_ID must contain only letters, digits, hyphens, or underscores.");
}

const templates = {
  nfe: open("/fixtures/nfe/nfe.xml"),
  cte: open("/fixtures/cte/cte.xml"),
  nfse: open("/fixtures/nfse/nfse-nacional.xml"),
};

const states = ["SP", "RJ", "MG", "PR"];
const payloadSizes = [1024, 16 * 1024, 64 * 1024];

export const apiBaseUrl = `http://${authority}`;
export const apiHeaders = { "X-Api-Key": operationalApiKey };
export const safeRunId = runId;
export const loadRequestCount = new Counter("load_requests");
export const loadRequestErrors = new Rate("load_request_error_rate");
export const loadRequestDuration = new Trend("load_request_duration", true);
export const loadResponses201 = new Counter("load_responses_201");
export const loadResponses200 = new Counter("load_responses_200");

export function sequenceType(sequence) {
  return ["nfe", "cte", "nfse"][(sequence - 1) % 3];
}

export function payloadSize(sequence) {
  return payloadSizes[(sequence - 1) % payloadSizes.length];
}

export function makeXml(type, sequence, targetBytes = payloadSize(sequence)) {
  if (!Object.prototype.hasOwnProperty.call(templates, type)
      || !Number.isSafeInteger(sequence)
      || sequence < 1) {
    throw new Error("Unsupported synthetic document parameters.");
  }

  const fiscalKeyLength = type === "nfse" ? 50 : 44;
  const key = String(sequence).padStart(fiscalKeyLength, "0");
  let xml = templates[type];

  if (type === "nfe") {
    xml = replaceRequired(xml, /Id="NFe[0-9]{44}"/, `Id="NFe${key}"`);
  } else if (type === "cte") {
    xml = replaceRequired(xml, /Id="CTe[0-9]{44}"/, `Id="CTe${key}"`);
  } else {
    xml = replaceRequired(xml, /Id="NFS[0-9]{50}"/, `Id="NFS${key}"`);
  }

  const category = String(((sequence - 1) % 25) + 1).padStart(2, "0");
  const issuer = `LOAD-ISSUER-${category}`;
  const recipient = `LOAD-RECIPIENT-${String(((sequence - 1) % 10) + 1).padStart(2, "0")}`;
  xml = replaceRequired(xml, /<CNPJ>[^<]*<\/CNPJ>/, `<CNPJ>${issuer}</CNPJ>`);

  if (type !== "cte") {
    xml = replaceRequired(xml, /<CPF>[^<]*<\/CPF>/, `<CPF>${recipient}</CPF>`);
  }

  if (type !== "nfse") {
    const state = states[(sequence - 1) % states.length];
    xml = replaceRequired(xml, /<UF>[A-Z]{2}<\/UF>/, `<UF>${state}</UF>`);
  }

  const day = String(2 + ((sequence - 1) % 30)).padStart(2, "0");
  const issuedAt = type === "cte"
    ? `2025-01-${day}T13:30:00+00:00`
    : `2025-01-${day}T10:30:00-03:00`;
  const dateElement = type === "nfse" ? "dhProc" : "dhEmi";
  xml = replaceRequired(
    xml,
    new RegExp(`<${dateElement}>[^<]*<\\/${dateElement}>`),
    `<${dateElement}>${issuedAt}</${dateElement}>`,
  );

  const amount = (100 + ((sequence * 37) % 900) + 0.25).toFixed(2);
  const amountElement = type === "nfe" ? "vNF" : type === "cte" ? "vTPrest" : "vServ";
  xml = replaceRequired(
    xml,
    new RegExp(`<${amountElement}>[^<]*<\\/${amountElement}>`),
    `<${amountElement}>${amount}</${amountElement}>`,
  );

  return padXml(xml, targetBytes);
}

export function requestParams(operation, phase = "load") {
  const timeoutSeconds = boundedInteger(__ENV.REQUEST_TIMEOUT_SECONDS, 10, 1, 30);
  return {
    headers: apiHeaders,
    timeout: `${timeoutSeconds}s`,
    tags: {
      name: operation,
      url: operation,
      operation,
      phase,
    },
  };
}

export function uploadDocument(type, sequence, phase = "load") {
  const filename = `${type}-synthetic.xml`;
  const xml = makeXml(type, sequence);
  return {
    xml,
    response: httpPostUpload(xml, filename, phase),
  };
}

export function recordLoadResponse(operation, response, expectedStatus, bodyIsValid = true) {
  const success = response.status === expectedStatus && bodyIsValid;
  const tags = { operation };
  loadRequestCount.add(1, tags);
  loadRequestErrors.add(success ? 0 : 1, tags);
  loadRequestDuration.add(response.timings.duration, tags);

  if (response.status === 201) {
    loadResponses201.add(1, tags);
  } else if (response.status === 200) {
    loadResponses200.add(1, tags);
  }

  return success;
}

export function parseDocumentId(response) {
  try {
    const id = JSON.parse(response.body).id;
    return typeof id === "string"
      && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id)
      ? id
      : null;
  } catch {
    return null;
  }
}

export function summaryOutput(data, prefix) {
  const summary = JSON.stringify(data, null, 2);
  return {
    [`/reports/${prefix}.json`]: summary,
    stdout: `Sanitized k6 summary written to /reports/${prefix}.json\n`,
  };
}

export function loadFilename(scenario, profile) {
  return `${scenario}-${profile}-${safeRunId}`;
}

export function localApiUrl(pathAndQuery) {
  return `${apiBaseUrl}${pathAndQuery}`;
}

function httpPostUpload(xml, filename, phase) {
  return http.post(
    localApiUrl("/api/v1/fiscal-documents"),
    { file: http.file(xml, filename, "application/xml") },
    requestParams("POST /api/v1/fiscal-documents", phase),
  );
}

function replaceRequired(xml, pattern, replacement) {
  if (!pattern.test(xml)) {
    throw new Error("Synthetic XML template does not match the supported parser profile.");
  }
  return xml.replace(pattern, replacement);
}

function padXml(xml, targetBytes) {
  if (!Number.isSafeInteger(targetBytes) || targetBytes < 0 || targetBytes > 64 * 1024) {
    throw new Error("Synthetic payload size must be between 0 and 64 KiB.");
  }

  const marker = "<!--load-test-padding:";
  const suffix = "-->";
  const baseBytes = new TextEncoder().encode(`${xml}${marker}${suffix}`).length;
  const paddingLength = Math.max(0, targetBytes - baseBytes);
  return `${xml}${marker}${"x".repeat(paddingLength)}${suffix}`;
}

function boundedInteger(value, fallback, minimum, maximum) {
  const parsed = value === undefined ? fallback : Number(value);
  if (!Number.isInteger(parsed) || parsed < minimum || parsed > maximum) {
    throw new Error(`Configuration value must be an integer from ${minimum} through ${maximum}.`);
  }
  return parsed;
}

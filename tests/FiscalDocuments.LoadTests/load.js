import exec from "k6/execution";
import http from "k6/http";
import { Counter, Rate, Trend } from "k6/metrics";
import { check, sleep } from "k6";
import {
  loadFilename,
  localApiUrl,
  makeXml,
  parseDocumentId,
  recordLoadResponse,
  requestParams,
  sequenceType,
  summaryOutput,
  uploadDocument,
} from "./common.js";

const allowedScenarios = new Set(["smoke", "ingest-new", "replay", "detail", "list", "filters", "mixed"]);
const scenarioName = __ENV.SCENARIO || "smoke";
const profileName = __ENV.PROFILE || "smoke";
if (!allowedScenarios.has(scenarioName)) {
  throw new Error("SCENARIO must be one of smoke, ingest-new, replay, detail, list, filters, or mixed.");
}

const profiles = {
  smoke: { executor: "per-vu-iterations", vus: 1, iterations: 1 },
  light: {
    executor: "constant-arrival-rate",
    rate: 1,
    timeUnit: "1s",
    duration: "60s",
    preAllocatedVUs: 2,
    maxVUs: 2,
  },
  moderate: {
    executor: "constant-arrival-rate",
    rate: 3,
    timeUnit: "1s",
    duration: "120s",
    preAllocatedVUs: 4,
    maxVUs: 6,
  },
  elevated: {
    executor: "constant-arrival-rate",
    rate: 5,
    timeUnit: "1s",
    duration: "120s",
    preAllocatedVUs: 6,
    maxVUs: 10,
  },
  closed: { executor: "constant-vus", vus: 5, duration: "60s" },
};

if (!Object.prototype.hasOwnProperty.call(profiles, profileName)) {
  throw new Error("PROFILE must be smoke, light, moderate, elevated, or closed.");
}

const profile = { ...profiles[profileName] };
if (profileName === "closed") {
  profile.vus = boundedInteger(__ENV.VUS, profile.vus, 1, 10);
  profile.duration = `${boundedInteger(__ENV.DURATION_SECONDS, 60, 1, 120)}s`;
} else if (profileName !== "smoke") {
  profile.rate = boundedInteger(__ENV.RATE, profile.rate, 1, 5);
  profile.maxVUs = boundedInteger(__ENV.MAX_VUS, profile.maxVUs, 1, 10);
  profile.preAllocatedVUs = Math.min(profile.maxVUs, profile.preAllocatedVUs);
  profile.duration = `${boundedInteger(
    __ENV.DURATION_SECONDS,
    Number.parseInt(profile.duration, 10),
    1,
    120,
  )}s`;
}

const expectedSeedCount = boundedInteger(__ENV.EXPECTED_DOCS, 1000, 1, 1000);
const loadScenarioErrors = new Rate("load_scenario_error_rate");
const measuredOperations = [
  "document_detail",
  "list_first_page",
  "filters_smoke",
  "ingest_new",
  "idempotent_replay",
  "paged_list",
  "combined_filters",
];
const operationMetrics = Object.fromEntries(measuredOperations.map((operation) => [
  operation,
  {
    requests: new Counter(`load_requests_${operation}`),
    errors: new Rate(`load_request_error_rate_${operation}`),
    duration: new Trend(`load_request_duration_${operation}`, true),
    responses200: new Counter(`load_responses_200_${operation}`),
    responses201: new Counter(`load_responses_201_${operation}`),
    responsesOther: new Counter(`load_responses_other_${operation}`),
  },
]));

export const options = {
  discardResponseBodies: false,
  summaryTrendStats: ["avg", "min", "med", "max", "p(90)", "p(95)", "p(99)"],
  thresholds: {
    checks: ["rate>0.999999"],
    http_req_failed: ["rate<0.000001"],
    load_request_error_rate: ["rate<0.000001"],
    load_scenario_error_rate: ["rate<0.000001"],
  },
  scenarios: {
    fiscal_documents: {
      ...profile,
      exec: "runScenario",
    },
  },
};

export function setup() {
  const pages = [];
  const firstPage = getList(1, 100, "setup");
  if (firstPage.status !== 200) {
    throw new Error("Unable to read the prepared synthetic dataset.");
  }

  let first;
  try {
    first = JSON.parse(firstPage.body);
  } catch {
    throw new Error("Prepared dataset response was not valid JSON.");
  }

  if (!Array.isArray(first.items) || first.totalCount < expectedSeedCount) {
    throw new Error("Prepared dataset contains fewer documents than configured.");
  }

  pages.push(...first.items);
  const pageCount = Math.ceil(first.totalCount / 100);
  for (let pageNumber = 2; pageNumber <= pageCount; pageNumber += 1) {
    const response = getList(pageNumber, 100, "setup");
    if (response.status !== 200) {
      throw new Error("Unable to enumerate the prepared synthetic dataset.");
    }

    let result;
    try {
      result = JSON.parse(response.body);
    } catch {
      throw new Error("Prepared dataset page was not valid JSON.");
    }

    if (!Array.isArray(result.items)) {
      throw new Error("Prepared dataset page did not contain items.");
    }
    pages.push(...result.items);
  }

  const idempotentSeed = uploadDocument("nfe", 1, "setup").response;
  const idempotentId = parseDocumentId(idempotentSeed);
  if (idempotentSeed.status !== 200 || idempotentId === null) {
    throw new Error("Idempotency seed was not present in the prepared dataset.");
  }

  return {
    ids: pages.map((item) => item.id),
    totalCount: first.totalCount,
    idempotentId,
  };
}

export function runScenario(data) {
  const iteration = exec.scenario.iterationInTest;
  let success = false;

  try {
    if (scenarioName === "smoke") {
      success = runSmoke(data, iteration);
    } else if (scenarioName === "ingest-new") {
      success = runNewIngestion(iteration);
    } else if (scenarioName === "replay") {
      success = runReplay(data);
    } else if (scenarioName === "detail") {
      success = runDetail(data, iteration);
    } else if (scenarioName === "list") {
      success = runList(data, iteration);
    } else if (scenarioName === "filters") {
      success = runFilters(iteration);
    } else {
      success = runMixed(data, iteration);
    }
  } catch (error) {
    loadScenarioErrors.add(1, { scenario: scenarioName });
    check(null, {
      "scenario completed without a script error": () => false,
    }, { operation: scenarioName });
    throw error;
  }

  loadScenarioErrors.add(success ? 0 : 1, { scenario: scenarioName });
  if (profileName === "closed") {
    sleep(1);
  }
}

export function handleSummary(data) {
  const name = loadFilename(scenarioName, profileName);
  return summaryOutput(data, name);
}

function runSmoke(data, iteration) {
  const documentId = data.ids[iteration % data.ids.length];
  const detail = getDetail(documentId, true);
  const list = getList(1, 20, "load");
  const listValid = validateListResponse(list, "list_first_page");
  const filtered = getFilteredDocuments("?stateCode=SP&type=NFe");
  const filterValid = validateListResponse(filtered, "filters_smoke");
  const fresh = runNewIngestion(iteration);
  const replay = runReplay(data);
  return detail && listValid && filterValid && fresh && replay;
}

function runNewIngestion(iteration) {
  const runOffset = boundedInteger(__ENV.RUN_NUMBER, 1, 1, 1000) * 1_000_000;
  const sequence = 10_000_000 + runOffset + iteration;
  const type = sequenceType(iteration + 1);
  const { response } = uploadDocument(type, sequence, "load");
  const id = parseDocumentId(response);
  const success = recordOperationResponse("ingest_new", response, 201, id !== null);
  check(response, {
    "distinct synthetic upload returns 201": () => success,
  }, { operation: "ingest_new" });
  return success;
}

function runReplay(data) {
  const response = http.post(
    localApiUrl("/api/v1/fiscal-documents"),
    { file: http.file(makeXml("nfe", 1), "nfe-synthetic.xml", "application/xml") },
    requestParams("POST /api/v1/fiscal-documents", "load"),
  );
  const id = parseDocumentId(response);
  const success = recordOperationResponse("idempotent_replay", response, 200, id === data.idempotentId);
  check(response, {
    "identical replay returns original ID with 200": () => success,
  }, { operation: "idempotent_replay" });
  return success;
}

function runDetail(data, iteration) {
  const documentId = data.ids[(iteration * 7919 + 104729) % data.ids.length];
  return getDetail(documentId, true);
}

function getDetail(documentId, measured) {
  const route = "GET /api/v1/fiscal-documents/{id}";
  const response = http.get(
    localApiUrl(`/api/v1/fiscal-documents/${documentId}`),
    requestParams(route, measured ? "load" : "setup"),
  );
  let bodyId = null;
  try {
    bodyId = JSON.parse(response.body).id;
  } catch {
    bodyId = null;
  }
  const valid = response.status === 200 && bodyId === documentId;
  if (measured) {
    recordMeasured("document_detail", response, 200, valid);
  }
  return valid;
}

function runList(data, iteration) {
  const pageSizes = [20, 50, 100];
  const pageSize = pageSizes[iteration % pageSizes.length];
  const totalPages = Math.max(1, Math.ceil(data.totalCount / pageSize));
  const positions = [1, Math.max(1, Math.ceil(totalPages / 2)), totalPages];
  const pageNumber = positions[Math.floor(iteration / pageSizes.length) % positions.length];
  const response = getList(pageNumber, pageSize, "load");
  return validateListResponse(response, "paged_list");
}

function runFilters(iteration) {
  const cases = [
    "?issuedFrom=2025-01-02T00%3A00%3A00Z&issuedBefore=2025-01-03T00%3A00%3A00Z",
    "?taxId=LOAD-ISSUER-01",
    "?stateCode=SP",
    "?type=NFe",
    "?taxId=LOAD-ISSUER-01&stateCode=SP&type=NFe&issuedFrom=2025-01-02T00%3A00%3A00Z&issuedBefore=2025-01-03T00%3A00%3A00Z",
  ];
  const response = getFilteredDocuments(cases[iteration % cases.length]);
  return validateListResponse(response, "combined_filters");
}

function runMixed(data, iteration) {
  const slot = iteration % 20;
  if (slot < 8) {
    return runDetail(data, iteration);
  }
  if (slot < 13) {
    return runList(data, iteration);
  }
  if (slot < 17) {
    return runFilters(iteration);
  }
  if (slot < 19) {
    return runNewIngestion(iteration);
  }
  return runReplay(data);
}

function getList(pageNumber, pageSize, phase) {
  return http.get(
    localApiUrl(`/api/v1/fiscal-documents?pageNumber=${pageNumber}&pageSize=${pageSize}`),
    requestParams("GET /api/v1/fiscal-documents", phase),
  );
}

function getFilteredDocuments(query) {
  return http.get(
    localApiUrl(`/api/v1/fiscal-documents${query}`),
    requestParams("GET /api/v1/fiscal-documents", "load"),
  );
}

function validateListResponse(response, operation) {
  let valid = false;
  try {
    const body = JSON.parse(response.body);
    valid = response.status === 200
      && Array.isArray(body.items)
      && Number.isInteger(body.pageNumber)
      && body.totalCount >= 0;
  } catch {
    valid = false;
  }
  recordMeasured(operation, response, 200, valid);
  return valid;
}

function recordMeasured(operation, response, expectedStatus, valid) {
  const success = recordOperationResponse(operation, response, expectedStatus, valid);
  check(response, {
    "operation returned expected status and shape": () => success,
  }, { operation });
  return success;
}

function recordOperationResponse(operation, response, expectedStatus, bodyIsValid) {
  const metrics = operationMetrics[operation];
  if (!metrics) {
    throw new Error("Unrecognized measured operation.");
  }

  const success = recordLoadResponse(operation, response, expectedStatus, bodyIsValid);
  metrics.requests.add(1);
  metrics.errors.add(success ? 0 : 1);
  metrics.duration.add(response.timings.duration);
  if (response.status === 200) {
    metrics.responses200.add(1);
  } else if (response.status === 201) {
    metrics.responses201.add(1);
  } else {
    metrics.responsesOther.add(1);
  }
  return success;
}

function boundedInteger(value, fallback, minimum, maximum) {
  const parsed = value === undefined ? fallback : Number(value);
  if (!Number.isInteger(parsed) || parsed < minimum || parsed > maximum) {
    throw new Error(`Configuration value must be an integer from ${minimum} through ${maximum}.`);
  }
  return parsed;
}

import exec from "k6/execution";
import { Counter, Rate, Trend } from "k6/metrics";
import {
  loadFilename,
  parseDocumentId,
  sequenceType,
  summaryOutput,
  uploadDocument,
} from "./common.js";
import { check, fail } from "k6";

const documentCount = Number(__ENV.DOC_COUNT || 1000);
if (!Number.isInteger(documentCount) || documentCount < 1 || documentCount > 1000) {
  throw new Error("DOC_COUNT must be between 1 and 1000.");
}

const preparationDuration = new Trend("preparation_request_duration", true);
const preparationErrors = new Rate("preparation_request_error_rate");
const preparationCreated = new Counter("preparation_responses_201");

export const options = {
  vus: 1,
  iterations: documentCount,
  discardResponseBodies: false,
  summaryTrendStats: ["avg", "min", "med", "max", "p(90)", "p(95)", "p(99)"],
};

export default function () {
  const sequence = exec.scenario.iterationInTest + 1;
  const type = sequenceType(sequence);
  const { response } = uploadDocument(type, sequence, "preparation");
  const id = parseDocumentId(response);
  const valid = response.status === 201 && id !== null;

  preparationDuration.add(response.timings.duration, { type });
  preparationErrors.add(valid ? 0 : 1, { type });
  if (response.status === 201) {
    preparationCreated.add(1, { type });
  }

  if (!check(response, {
    "preparation created one distinct document": () => valid,
  }, { type })) {
    fail("Synthetic dataset preparation failed; stopping this run.");
  }
}

export function handleSummary(data) {
  const name = loadFilename("prepare", "seed");
  return summaryOutput(data, name);
}

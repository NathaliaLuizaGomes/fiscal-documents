import { check } from "k6";
import { makeXml } from "./common.js";

export const options = {
  vus: 1,
  iterations: 1,
  discardResponseBodies: true,
};

export default function () {
  const cases = [
    { type: "nfe", sequence: 1, keyLength: 44 },
    { type: "cte", sequence: 2, keyLength: 44 },
    { type: "nfse", sequence: 3, keyLength: 50 },
  ];

  for (const testCase of cases) {
    for (const targetBytes of [1024, 16 * 1024, 64 * 1024]) {
      const xml = makeXml(testCase.type, testCase.sequence, targetBytes);
      const bytes = new TextEncoder().encode(xml).length;
      const prefix = testCase.type === "nfe" ? "NFe" : testCase.type === "cte" ? "CTe" : "NFS";
      const valid = bytes === targetBytes
        && xml.includes(`Id="${prefix}${String(testCase.sequence).padStart(testCase.keyLength, "0")}"`)
        && xml.includes("<CNPJ>LOAD-ISSUER-");
      if (!check(valid, {
        "synthetic fixture retains identity and exact payload size": (result) => result,
      })) {
        throw new Error("Synthetic fixture generation validation failed.");
      }
    }
  }
}

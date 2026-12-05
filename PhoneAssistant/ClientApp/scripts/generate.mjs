import { execFileSync } from "node:child_process";
import {
  existsSync,
  mkdtempSync,
  readFileSync,
  renameSync,
  rmSync,
} from "node:fs";
import { join } from "node:path";
import process from "node:process";

const schema = ".generated/admin.json";
if (!JSON.parse(readFileSync(schema, "utf8")).openapi?.startsWith("3.0.")) {
  throw new Error("Expected OpenAPI 3.0 from dotnet build.");
}

const staging = mkdtempSync(".generated/client-");
try {
  execFileSync(
    process.execPath,
    ["node_modules/openapi2aspida/bin/index.js", "-i", schema, "-o", staging],
    { stdio: "inherit" },
  );
  if (!existsSync(join(staging, "$api.ts"))) {
    throw new Error("openapi2aspida did not generate a client.");
  }

  rmSync("src/api", { recursive: true, force: true });
  renameSync(staging, "src/api");
} finally {
  rmSync(staging, { recursive: true, force: true });
}

import { execFileSync } from "node:child_process";
import {
  existsSync,
  mkdtempSync,
  readFileSync,
  renameSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { join } from "node:path";
import process from "node:process";

const schema = ".generated/admin.json";
if (!JSON.parse(readFileSync(schema, "utf8")).openapi?.startsWith("3.0.")) {
  throw new Error("Expected OpenAPI 3.0 from dotnet build.");
}

const staging = mkdtempSync(".generated/client-");
try {
  // ASP.NET は nullable の配列要素にも null 専用の anyOf 分岐を付ける。
  // aspida が空の型を生成しないよう、入力コピーだけで重複する分岐を除く。
  const input = schema + ".aspida.json";
  const spec = JSON.parse(readFileSync(schema, "utf8"), (_, value) => {
    if (value?.nullable && Array.isArray(value.anyOf))
      value.anyOf = value.anyOf.filter(
        (item) => !(item.enum?.length === 1 && item.enum[0] === null),
      );
    return value;
  });
  writeFileSync(input, JSON.stringify(spec));
  execFileSync(
    process.execPath,
    ["node_modules/openapi2aspida/bin/index.js", "-i", input, "-o", staging],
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

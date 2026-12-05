import { readFileSync } from "node:fs";
import { spawnSync } from "node:child_process";

const [configPath, tag] = process.argv.slice(2);
const { config } = JSON.parse(readFileSync(configPath, "utf8"));
const changes = config.Env.map((value) => `ENV ${value}`);
changes.push(
  `USER ${config.User}`,
  `WORKDIR ${config.WorkingDir}`,
  `ENTRYPOINT ${JSON.stringify(config.Entrypoint)}`,
);

const result = spawnSync(
  "docker",
  ["import", ...changes.flatMap((change) => ["--change", change]), "-", tag],
  { stdio: "inherit" },
);
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;

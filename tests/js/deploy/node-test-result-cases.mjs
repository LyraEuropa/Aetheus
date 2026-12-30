// SPDX-License-Identifier: EUPL-1.2
// What node-test-result.test.mjs and node-test-result-pipelines.test.mjs share: the cases a step that runs node --test
// must tell apart, run with the real shell of the step against the real node. The callers read the pipeline files, so
// that the public distribution, which leaves .pipeline out, can leave the second one out too.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

const green = 'import test from "node:test";\ntest("is green", () => {});\n';
const red = 'import test from "node:test";\ntest("group", async t => { await t.test("is red", () => { throw new Error("no\\n  exitCode: 7"); }); });\n';
const cases = [
  ["a green suite", { "a.test.mjs": green }, "green"],
  ["a red test", { "a.test.mjs": red, "b.test.mjs": green }, "red"],
  ["a file that does not parse", { "a.test.mjs": "const = ;\n", "b.test.mjs": green }, "broken"],
  ["a missing module", { "a.test.mjs": 'import "./zz-absent.mjs";\n' }, "broken"],
  ["a killed process", { "a.test.mjs": 'process.kill(process.pid, "SIGKILL");\nawait new Promise(() => setInterval(() => {}, 1000));\n' }, "broken"],
  ["a red test beside a file that does not parse", { "a.test.mjs": red, "b.test.mjs": "const = ;\n" }, "broken"]
];

// The block scalar that follows a YAML line, without its indentation.
export function block(source, header) {
  const lines = source.split("\n");
  const start = lines.findIndex(line => line === header);
  assert.notEqual(start, -1, `${header} is not in the pipeline any more`);
  const indent = lines[start + 1].match(/^ */)[0];
  const end = lines.findIndex((line, index) => index > start && line.trim() !== "" && !line.startsWith(indent));
  return lines.slice(start + 1, end).map(line => line.slice(indent.length)).join("\n");
}

export function between(source, first, last) {
  const start = source.indexOf(first);
  const end = source.indexOf(last, start);
  assert.ok(start >= 0 && end > start, `${first} is not in the pipeline any more`);
  return source.slice(start, end + last.length);
}

/** One test per case and reader: [pipeline, test folder, shell of the step, the variable a red test publishes]. */
export function testReaders(readers) {
  for (const [pipeline, folder, script, published] of readers) {
    for (const [name, files, expected] of cases) {
      test(`${pipeline}: ${name} is ${expected === "broken" ? "no test result" : "a result"}`, () => {
        const root = mkdtempSync(join(tmpdir(), "zz-node-test-result-"));
        try {
          mkdirSync(join(root, folder), { recursive: true });
          for (const [file, content] of Object.entries(files)) writeFileSync(join(root, folder, file), content);
          writeFileSync(join(root, "step.sh"), script + "\n");
          // Without it the inner node believes it is a file of this very run and reports to it.
          const { NODE_TEST_CONTEXT: _, ...env } = process.env;
          const run = spawnSync("sh", ["-eu", "step.sh"], {
            cwd: root, encoding: "utf8", env: { ...env, NODE: process.execPath.replace(/\\/g, "/") }
          });
          const output = run.stdout + run.stderr;
          assert.equal(run.status, expected === "broken" ? 1 : 0, output);
          assert.equal(run.stdout.includes(published), expected === "red", output);
          if (expected === "red") assert.match(run.stderr, /is red/);
          if (expected === "broken") assert.match(run.stderr, /no test result/);
          if (pipeline === "aetheus-ci" && expected === "green") assert.ok(run.stdout.includes("DEPLOY_SCRIPT_TEST_STATUS]0"), output);
        } finally {
          rmSync(root, { recursive: true, force: true });
        }
      });
    }
  }
}

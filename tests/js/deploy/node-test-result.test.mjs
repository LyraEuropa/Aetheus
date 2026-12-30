// SPDX-License-Identifier: EUPL-1.2
// PIPE-28: a red test ends a run Success graded F, and what is no test result still fails the step. node --test gives the same
// exit code 1 to a red test, to a file that does not parse, to a missing module and to a process that was killed: only its TAP
// report tells them apart. The shell of the pipeline template that reads it is run here for real, against the real node.
import { readFileSync } from "node:fs";
import { block, testReaders } from "./node-test-result-cases.mjs";

const text = path => readFileSync(path, "utf8").replace(/\r\n/g, "\n");
const nodeStage = text("deploy/pipeline-templates/generic/application-ci.yaml");
const nodeStep = nodeStage.slice(nodeStage.indexOf("      - name: Run the Node built-in tests\n"));

testReaders([["application-ci", "tests", block(nodeStep, "        shell: |"), "UNIT_TEST_GATE_STATUS]1"]]);

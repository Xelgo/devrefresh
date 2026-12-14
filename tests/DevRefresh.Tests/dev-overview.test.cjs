const test = require("node:test");
const assert = require("node:assert/strict");
const vm = require("node:vm");
const fs = require("node:fs");
const path = require("node:path");
const script = fs.readFileSync(path.join(__dirname, "../../src/DevRefresh/wwwroot/dev-overview.js"), "utf8");
const app = vm.createContext({ esc: String, number: String });
vm.runInContext(script, app);
const GB = 1024 ** 3;
const databases = [
  { name: "bp_dev_ann", sourceKey: "bp", ownerKey: "ann", state: "ONLINE", sizeBytes: 3 * GB, logBytes: GB, isTestContour: false },
  { name: "bp_dev_ann_edt", sourceKey: "bp", ownerKey: "ann", state: "ONLINE", sizeBytes: GB, logBytes: null, isTestContour: false },
  { name: "ut_dev_ann", sourceKey: "ut", ownerKey: "ann", state: "OFFLINE", sizeBytes: null, logBytes: null, isTestContour: false },
  { name: "bp_tk", sourceKey: "bp", ownerKey: "", state: "ONLINE", sizeBytes: 5 * GB, logBytes: 0, isTestContour: true }
];
const filter = options => app.overviewRows(databases, { query: "", contour: "dev", ...options });

test("overview combines contour, name, owner, type and inclusive size filters", () => {
  assert.equal(filter({}).length, 3);
  assert.deepEqual(filter({ contour: "test" }), [databases[3]]);
  assert.deepEqual(filter({ query: " ANN ", contour: "all", ownerKey: "ann", sourceKey: "bp", minimum: "1.5" }), [databases[0]]);
  assert.deepEqual(filter({ minimum: "3" }), [databases[0]]);
  assert.deepEqual(filter({ query: "=BP_DEV_ANN" }), [databases[0]]);
  assert.equal(filter({ ownerKey: "other" }).length, 0);
});

test("overview distinguishes missing sizes from zero and never guesses the log split", () => {
  const summary = app.overviewSummary(databases);
  assert.equal(summary.sizeBytes, 9 * GB);
  assert.equal(summary.logBytes, GB);
  assert.equal(summary.known, 3);
  assert.equal(summary.logs, 2);
  assert.equal(app.overviewSummary([databases[2]]).sizeBytes, null);
  assert.equal(app.overviewSummary([databases[3]]).logBytes, 0);
  const groups = app.overviewGroups(filter({}), "ownerKey");
  assert.equal(groups.length, 1);
  assert.equal(groups[0].count, 3);
  assert.equal(groups[0].sizeBytes, 4 * GB);
  assert.match(app.overviewChart(groups, "ownerKey"), /class="overview-unknown"/);
  assert.match(app.overviewChart([databases[0]]), /width="33\.33\d*%" height="9" class="overview-log"/);
  assert.doesNotMatch(app.overviewResults([databases[2]], 4), /NaN|Infinity|data-detail=/);
});

test("charts limit ranks, table keeps every row and sorts unknown values last", () => {
  const rows = Array.from({ length: 8 }, (_, i) => ({ ...databases[0], name: "db" + i, sizeBytes: (i + 1) * GB }));
  const chart = app.overviewChart(rows);
  assert.equal(chart.match(/data-database=/g).length, 6);
  assert.ok(chart.indexOf("db7") < chart.indexOf("db6"));
  assert.doesNotMatch(chart, /db0|db1/);
  assert.equal(app.overviewTable(rows).match(/data-detail=/g).length, 8);
  for (const descending of [true, false]) {
    const sorted = [...databases].sort((a, b) => app.overviewOrder(a, b, { key: "sizeBytes", descending }));
    assert.equal(sorted.at(-1), databases[2]);
    assert.equal(sorted[0], databases[descending ? 3 : 1]);
  }
});

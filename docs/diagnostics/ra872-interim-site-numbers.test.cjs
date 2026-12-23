"use strict";

// Behaviour tests for the mongosh diagnostic ra872-interim-site-numbers.js, run
// with Node's built-in test runner (no dependencies), as for ra292. The script
// reads the globals `db`, `print`, `printjson` and optionally `RA872_TARGET_DB`,
// so each test installs stand-ins for those and loads a fresh copy of it.
//
//   node --test docs/diagnostics/*.test.cjs

const { test, afterEach } = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");

const SCRIPT = path.join(__dirname, "ra872-interim-site-numbers.js");
const GLOBALS = ["db", "print", "printjson", "RA872_TARGET_DB"];

function harness(items = [], renumbered = 0) {
    const state = {
        output: [],
        queries: [],
        counts: [],
        database: null,
        collection: null,
    };
    state.collection = {
        find(filter, projection) {
            state.queries.push({ filter, projection });
            return { sort: () => ({ forEach: (fn) => items.forEach(fn) }) };
        },
        countDocuments(filter) {
            state.counts.push(filter);
            return renumbered;
        },
    };
    globalThis.db = {
        getSiblingDB: (name) => {
            state.database = name;
            return { getCollection: () => state.collection };
        },
    };
    globalThis.print = (line) => state.output.push(String(line));
    globalThis.printjson = (value) => state.output.push(JSON.stringify(value));
    return state;
}

function load(targetDb) {
    if (targetDb !== undefined) {
        globalThis.RA872_TARGET_DB = targetDb;
    }
    delete require.cache[SCRIPT];
    require(SCRIPT);
}

// The script prints a heading, then its result, for A and B.
const results = (state) =>
    state.output.filter((_, i) => i % 2 === 1).map((line) => JSON.parse(line));

afterEach(() => {
    for (const name of GLOBALS) delete globalThis[name];
    delete require.cache[SCRIPT];
});

test("reads the case management database by default, and another when named", () => {
    const byDefault = harness();
    load();
    assert.equal(byDefault.database, "epr-register-case-management");

    for (const name of GLOBALS) delete globalThis[name];
    const named = harness();
    load("other-db");
    assert.equal(named.database, "other-db");
});

test("lists work items holding a legacy number in any of the four places, with only those numbers", () => {
    const state = harness([
        {
            _id: "in-year-list",
            typeId: "add-overseas-site",
            stateId: "assessment-started",
            payload: {
                site: {
                    interimSites: [
                        { siteNumber: "SN-0101" },
                        { siteNumber: "002" },
                    ],
                },
            },
        },
        {
            _id: "in-year-mirror",
            typeId: "add-overseas-site",
            stateId: "approved",
            payload: { site: { interimSite: { siteNumber: "SN-0102" } } },
        },
        {
            _id: "re-accreditation",
            typeId: "re-accreditation",
            stateId: "approved",
            payload: {
                overseasSites: {
                    sites: [
                        {
                            interimSites: [{ siteNumber: "001" }],
                            interimSite: { siteNumber: "sn-0001" },
                        },
                        { interimSites: [{ siteNumber: "INT-001" }] },
                    ],
                },
            },
        },
    ]);

    load();

    const [a] = results(state);
    assert.equal(a.total, 3);
    assert.deepEqual(a.byTypeAndState, {
        "add-overseas-site / assessment-started": 1,
        "add-overseas-site / approved": 1,
        "re-accreditation / approved": 1,
    });
    assert.deepEqual(
        a.shown.map((item) => item.numbers),
        [["SN-0101"], ["SN-0102"], ["sn-0001", "INT-001"]],
    );
});

test("a work item whose interim sites are all three digits is not counted, whatever the query returned", () => {
    const state = harness([
        {
            _id: "renumbered",
            typeId: "re-accreditation",
            stateId: "approved",
            payload: {
                overseasSites: {
                    sites: [
                        {
                            interimSites: [{ siteNumber: "003" }],
                            interimSite: { siteNumber: "003" },
                        },
                    ],
                },
            },
        },
        {
            _id: "no-interims",
            typeId: "add-overseas-site",
            stateId: "approved",
            payload: { site: {} },
        },
    ]);

    load();

    assert.equal(results(state)[0].total, 0);
});

test("queries every place an interim site number is held, for numbers that are not three digits", () => {
    const state = harness();

    load();

    const { filter } = state.queries[0];
    assert.equal(filter.$or.length, 4);
    // $not holds the three-digit pattern: the query asks for numbers that do not match it.
    const pattern = filter.$or[1]["payload.site.interimSite.siteNumber"].$not;
    assert.ok(pattern.test("003"));
    assert.ok(!pattern.test("SN-0101"));
});

test("counts the work items renumbered by RA-872", () => {
    const state = harness([], 7);

    load();

    assert.deepEqual(results(state)[1], { renumbered: 7 });
    assert.deepEqual(state.counts[0], {
        "auditLog.action": "interim-site-numbers-renumbered",
    });
});

test("refuses to write: every mutating method on the collection throws", () => {
    const state = harness();

    load();

    for (const method of [
        "insertOne",
        "updateMany",
        "deleteMany",
        "replaceOne",
        "bulkWrite",
        "drop",
    ]) {
        assert.throws(() => state.collection[method]({}), {
            message: /READ-ONLY diagnostic/,
        });
    }
});

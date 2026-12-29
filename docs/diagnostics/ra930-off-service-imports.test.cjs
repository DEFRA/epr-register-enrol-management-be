"use strict";

// Behaviour tests for the mongosh diagnostic ra930-off-service-imports.js, run
// with Node's built-in test runner (no dependencies), as for ra872. The script
// reads the globals `db`, `print`, `printjson` and optionally `RA930_TARGET_DB`,
// so each test installs stand-ins for those and loads a fresh copy of it.
//
//   node --test docs/diagnostics/*.test.cjs

const { test, afterEach } = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");

const SCRIPT = path.join(__dirname, "ra930-off-service-imports.js");
const GLOBALS = ["db", "print", "printjson", "RA930_TARGET_DB"];

function harness(items = [], { workItems = 10 } = {}) {
    const state = {
        output: [],
        queries: [],
        database: null,
        collection: null,
    };
    state.collection = {
        find(filter, projection) {
            state.queries.push({ filter, projection });
            return { sort: () => ({ forEach: (fn) => items.forEach(fn) }) };
        },
        countDocuments: () => workItems,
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
        globalThis.RA930_TARGET_DB = targetDb;
    }
    delete require.cache[SCRIPT];
    require(SCRIPT);
}

// The script prints one heading, then its result.
const result = (state) => JSON.parse(state.output[1]);

function imported(id, overrides = {}) {
    return {
        _id: id,
        typeId: "re-accreditation",
        stateId: "approved",
        payload: {
            applicationReference: `AP-${id}`,
            accreditationId: `A27ER50002700${id}PL`,
            accreditationStartDate: "2027-01-01",
            accreditationYear: 2027,
            paymentReference: "OFF-SERVICE-IMPORT",
            ...overrides.payload,
        },
        auditLog: overrides.auditLog ?? [
            { action: "work-item-submitted" },
            { action: "imported-off-service" },
        ],
        ...(overrides.stateId ? { stateId: overrides.stateId } : {}),
    };
}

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

test("finds the imported work items by their import audit entry, without reading names or contact details", () => {
    const state = harness();

    load();

    const { filter, projection } = state.queries[0];
    assert.deepEqual(filter, { "auditLog.action": "imported-off-service" });
    for (const field of Object.keys(projection)) {
        assert.ok(
            !/name|email|address|phone/i.test(field),
            `projects ${field}`,
        );
    }
});

test("lists each imported accreditation and reports a clean import as having no problems", () => {
    const state = harness([imported("01"), imported("02")]);

    load();

    const r = result(state);
    assert.equal(r.total, 2);
    assert.deepEqual(
        r.imports.map((i) => i.accreditationNumber),
        ["A27ER5000270001PL", "A27ER5000270002PL"],
    );
    assert.deepEqual(r.imports[0].problems, []);
    assert.equal(r.withProblems, 0);
});

test("flags an import that is not approved, has no number or start date, or was emailed", () => {
    const state = harness([
        imported("01", { stateId: "submitted" }),
        imported("02", { payload: { accreditationId: null } }),
        imported("03", { payload: { accreditationStartDate: "" } }),
        imported("04", {
            auditLog: [
                { action: "work-item-submitted" },
                { action: "imported-off-service" },
                { action: "notification-sent" },
            ],
        }),
    ]);

    load();

    const r = result(state);
    assert.deepEqual(
        r.imports.map((i) => i.problems),
        [
            ["not approved (submitted)"],
            ["no accreditation number"],
            ["no accreditation start date"],
            ["1 notification entry"],
        ],
    );
    assert.equal(r.withProblems, 4);
});

test("flags two imports holding the same accreditation number", () => {
    const state = harness([
        imported("01"),
        imported("01b", { payload: { accreditationId: "A27ER5000270001PL" } }),
    ]);

    load();

    const r = result(state);
    assert.deepEqual(r.duplicateAccreditationNumbers, ["A27ER5000270001PL"]);
    assert.ok(
        r.imports.every((i) =>
            i.problems.includes("accreditation number imported twice"),
        ),
    );
});

test("refuses to report on an empty collection, which is more likely the wrong database than a clean one", () => {
    const state = harness([], { workItems: 0 });

    assert.throws(() => load("mistyped-db"), {
        message: /mistyped-db\.workItems holds no work items/,
    });
    assert.equal(state.queries.length, 0);
    assert.equal(state.output.length, 0);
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

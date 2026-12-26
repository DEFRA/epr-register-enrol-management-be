/**
 * DIAGNOSTIC (READ-ONLY): the 2027 accreditations imported as approved off
 * service (RA-930), and anything wrong with them.
 *
 * This script LISTS. It does not modify anything, and it is wired so that it
 * cannot: see the read-only guard below. It uses find and countDocuments only,
 * never aggregate, so it is safe in production.
 *
 *   mongosh "mongodb://localhost:27017/epr-register-case-management" \
 *     docs/diagnostics/ra930-off-service-imports.js
 *
 * Another database: --eval "RA930_TARGET_DB='<name>'" before the file.
 *
 * WHY
 *
 * The operator backend's RA-930 migration imports each accreditation approved
 * off service from Re/Ex and records it here through
 * POST /work-items/re-accreditation/off-service-imports. Each one should be a
 * re-accreditation work item that is approved, holds its accreditation number
 * and start date, was never emailed, and is imported once. For each work item
 * with an imported-off-service audit entry this lists its id, state,
 * application reference, accreditation number, start date, year and payment
 * reference, and its problems:
 *
 *   - not approved
 *   - no accreditation number, or no accreditation start date
 *   - a notification-* audit entry (an email sent, skipped or failed)
 *   - an accreditation number another import also holds
 *
 * Expected after the import has run: withProblems 0.
 *
 * It prints no names, addresses or contact details.
 */

const TARGET_DB =
    typeof RA930_TARGET_DB !== "undefined" && RA930_TARGET_DB
        ? RA930_TARGET_DB
        : "epr-register-case-management";

const collection = db.getSiblingDB(TARGET_DB).getCollection("workItems");

// Read-only guard, as in ra872-interim-site-numbers.js: every mutating method
// on the collection handle throws, so an edit that later adds a write fails
// loudly. Belt-and-braces: run this with a read-only database user.
const MUTATING_METHODS = [
    "insert",
    "insertOne",
    "insertMany",
    "update",
    "updateOne",
    "updateMany",
    "replaceOne",
    "save",
    "remove",
    "deleteOne",
    "deleteMany",
    "findOneAndUpdate",
    "findOneAndReplace",
    "findOneAndDelete",
    "bulkWrite",
    "drop",
    "dropIndex",
    "dropIndexes",
    "createIndex",
    "renameCollection",
];
for (const method of MUTATING_METHODS) {
    collection[method] = function () {
        throw new Error(
            `ra930-off-service-imports is a READ-ONLY diagnostic; refusing to call ${method}(). ` +
                "Accreditations are imported by the operator backend's RA-930 migration.",
        );
    };
}

const IMPORT_ACTION = "imported-off-service";
const APPROVED = "approved";

// An empty collection is refused outright: it is far more likely a mistyped
// RA930_TARGET_DB than a case management with no work.
const workItemsExamined = collection.countDocuments({});
if (workItemsExamined === 0) {
    throw new Error(
        `ra930-off-service-imports: ${TARGET_DB}.workItems holds no work items. Is RA930_TARGET_DB the case management database?`,
    );
}

// What is wrong with one imported work item: none when it is as the import leaves it.
function problemsOf(item, payload) {
    const notifications = (item.auditLog ?? []).filter((entry) =>
        String(entry?.action ?? "").startsWith("notification-"),
    ).length;
    const problems = [];
    if (item.stateId !== APPROVED) {
        problems.push(`not approved (${item.stateId})`);
    }
    if (!payload.accreditationId) {
        problems.push("no accreditation number");
    }
    if (!payload.accreditationStartDate) {
        problems.push("no accreditation start date");
    }
    if (notifications > 0) {
        const noun = notifications === 1 ? "entry" : "entries";
        problems.push(`${notifications} notification ${noun}`);
    }
    return problems;
}

// One imported work item as the report lists it: ids, numbers and dates only.
function rowOf(item) {
    const payload = item.payload ?? {};
    return {
        id: item._id,
        typeId: item.typeId,
        stateId: item.stateId,
        applicationReference: payload.applicationReference ?? null,
        accreditationNumber: payload.accreditationId ?? null,
        accreditationStartDate: payload.accreditationStartDate ?? null,
        accreditationYear: payload.accreditationYear ?? null,
        paymentReference: payload.paymentReference ?? null,
        problems: problemsOf(item, payload),
    };
}

const imports = [];
collection
    .find(
        { "auditLog.action": IMPORT_ACTION },
        {
            _id: 1,
            typeId: 1,
            stateId: 1,
            "payload.applicationReference": 1,
            "payload.accreditationId": 1,
            "payload.accreditationStartDate": 1,
            "payload.accreditationYear": 1,
            "payload.paymentReference": 1,
            "auditLog.action": 1,
        },
    )
    .sort({ _id: 1 })
    .forEach((item) => imports.push(rowOf(item)));

const seen = new Map();
for (const item of imports) {
    if (item.accreditationNumber) {
        seen.set(
            item.accreditationNumber,
            (seen.get(item.accreditationNumber) ?? 0) + 1,
        );
    }
}
const duplicateAccreditationNumbers = [...seen]
    .filter(([, count]) => count > 1)
    .map(([number]) => number);
for (const item of imports) {
    if (duplicateAccreditationNumbers.includes(item.accreditationNumber)) {
        item.problems.push("accreditation number imported twice");
    }
}

print(
    `RA-930 accreditations imported as approved off service, in ${TARGET_DB} (expected: withProblems 0)`,
);
printjson({
    workItemsExamined,
    total: imports.length,
    withProblems: imports.filter((item) => item.problems.length > 0).length,
    duplicateAccreditationNumbers,
    imports,
});

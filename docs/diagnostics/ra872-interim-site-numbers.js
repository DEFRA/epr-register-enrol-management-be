/**
 * DIAGNOSTIC (READ-ONLY): work items still holding a legacy interim site
 * number after the domain model migration renumbered it (RA-872).
 *
 * This script COUNTS AND LISTS. It does not modify anything, and it is wired so
 * that it cannot: see the read-only guard below.
 *
 *   mongosh "mongodb://localhost:27017/epr-register-case-management" \
 *     docs/diagnostics/ra872-interim-site-numbers.js
 *
 * Another database: --eval "RA872_TARGET_DB='<name>'" before the file.
 *
 * WHY
 *
 * The operator backend's domain model migration renumbers every interim site
 * whose number is not three digits (SN-0101 becomes 003), and sends each
 * renumbering here (PUT /work-items/interim-site-numbers). Once its sender has
 * drained, and the final resend before phase 5 has run, no work item should
 * hold an interim site number that is not three digits. Any that do were not
 * reached: a closed item with InterimSiteRenumbering:IncludeClosed off, an
 * application not yet migrated, or a renumbering the backend marked
 * NeedsAttention.
 *
 *   A. work items holding an interim site number that is not three digits, in
 *      payload.site (in-year items) or payload.overseasSites.sites (re-
 *      accreditation items), in the interimSites list or the interimSite
 *      mirror. Expected before phase 5: total 0.
 *   B. how many work items carry an interim-site-numbers-renumbered audit
 *      entry, for context.
 *
 * It prints work item ids, types, states and interim site numbers only: no
 * names, addresses or contact details.
 *
 * Field-name note: MongoDB stores all C# properties as camelCase due to the
 * global CamelCaseElementNameConvention registered in MongoConversions.
 */

const TARGET_DB =
    typeof RA872_TARGET_DB !== "undefined" && RA872_TARGET_DB
        ? RA872_TARGET_DB
        : "epr-register-case-management";

const collection = db.getSiblingDB(TARGET_DB).getCollection("workItems");

// Read-only guard, as in ra292-isnewsite-audit.js: every mutating method on the
// collection handle throws, so an edit that later adds a write fails loudly.
// Belt-and-braces: run this with a read-only database user.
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
            `ra872-interim-site-numbers is a READ-ONLY diagnostic; refusing to call ${method}(). ` +
                "Work items are renumbered by the operator backend through PUT /work-items/interim-site-numbers.",
        );
    };
}

const SHOWN = 50;
const THREE_DIGITS = /^\d{3}$/;
const isLegacyNumber = (number) =>
    typeof number === "string" && !THREE_DIGITS.test(number);
const legacyNumber = { $type: "string", $not: THREE_DIGITS };

// Every interim site number a work item holds: the in-year item's one site and
// each re-accreditation site, each with its list and its mirror.
function interimNumbers(payload) {
    const sites = [
        payload?.site,
        ...(payload?.overseasSites?.sites ?? []),
    ].filter(Boolean);
    return sites.flatMap((site) => [
        ...(site.interimSites ?? []).map((interim) => interim?.siteNumber),
        site.interimSite?.siteNumber,
    ]);
}

const filter = {
    $or: [
        {
            "payload.site.interimSites": {
                $elemMatch: { siteNumber: legacyNumber },
            },
        },
        { "payload.site.interimSite.siteNumber": legacyNumber },
        {
            "payload.overseasSites.sites": {
                $elemMatch: {
                    interimSites: { $elemMatch: { siteNumber: legacyNumber } },
                },
            },
        },
        {
            "payload.overseasSites.sites": {
                $elemMatch: { "interimSite.siteNumber": legacyNumber },
            },
        },
    ],
};
const projection = {
    _id: 1,
    typeId: 1,
    stateId: 1,
    "payload.site.interimSites.siteNumber": 1,
    "payload.site.interimSite.siteNumber": 1,
    "payload.overseasSites.sites.interimSites.siteNumber": 1,
    "payload.overseasSites.sites.interimSite.siteNumber": 1,
};

// What it examined, so a wrong database or collection reads as one rather than as a clean "total: 0". An empty
// collection is refused outright: it is far more likely a mistyped RA872_TARGET_DB than a case management with no work.
const workItemsExamined = collection.countDocuments({});
if (workItemsExamined === 0) {
    throw new Error(
        `ra872-interim-site-numbers: ${TARGET_DB}.workItems holds no work items. Is RA872_TARGET_DB the case management database?`,
    );
}
const workItemsWithInterimSites = collection.countDocuments({
    $or: [
        { "payload.site.interimSites.0": { $exists: true } },
        { "payload.site.interimSite": { $exists: true } },
        { "payload.overseasSites.sites.interimSites.0": { $exists: true } },
        { "payload.overseasSites.sites.interimSite": { $exists: true } },
    ],
});

const byTypeAndState = {};
const shown = [];
let total = 0;
collection
    .find(filter, projection)
    .sort({ _id: 1 })
    .forEach((item) => {
        const numbers = [
            ...new Set(interimNumbers(item.payload).filter(isLegacyNumber)),
        ];
        if (numbers.length === 0) {
            return;
        }
        total++;
        const key = `${item.typeId} / ${item.stateId}`;
        byTypeAndState[key] = (byTypeAndState[key] ?? 0) + 1;
        if (shown.length < SHOWN) {
            shown.push({
                id: item._id,
                typeId: item.typeId,
                stateId: item.stateId,
                numbers,
            });
        }
    });

print(
    `A. work items holding an interim site number that is not three digits, in ${TARGET_DB} (expected before phase 5: total 0)`,
);
printjson({
    workItemsExamined,
    workItemsWithInterimSites,
    total,
    byTypeAndState,
    shown,
});

print(
    "B. work items with an interim-site-numbers-renumbered audit entry, for context",
);
printjson({
    renumbered: collection.countDocuments({
        "auditLog.action": "interim-site-numbers-renumbered",
    }),
});

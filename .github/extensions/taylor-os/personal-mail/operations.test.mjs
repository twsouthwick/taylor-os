import assert from "node:assert/strict";
import test from "node:test";
import {
    beginOperation,
    cancelOperation,
    failOperation,
    finishOperation,
    getOperationStatus,
    prepareOperation,
    pruneOperations,
} from "./operations.mjs";
import { chunks, messageSummary } from "./graph.mjs";
import { createCursorCodec } from "./pagination.mjs";

const personal = { alias: "personal", id: "account-one" };

test("operations are bound to immutable account identity and retain results", () => {
    const operation = prepareOperation(
        personal,
        "delete",
        { messageIds: ["one"] },
        {},
    );

    assert.throws(
        () => beginOperation(operation.id, { alias: "personal", id: "account-two" }),
        /cannot run against the currently selected account/,
    );
    assert.equal(beginOperation(operation.id, personal).id, operation.id);
    const completed = finishOperation(operation.id, {
        results: [{ messageId: "one", status: "unknown" }],
    });
    assert.equal(completed.state, "needs-review");
    const results = getOperationStatus(operation.id, personal).result?.results;
    assert.ok(results);
    assert.equal(results[0].status, "unknown");
    assert.throws(
        () => beginOperation(operation.id, personal),
        /already needs-review/,
    );
});

test("operations expire and can be canceled", () => {
    const expired = prepareOperation(personal, "delete", { messageIds: ["one"] }, {});
    pruneOperations(expired.expiresAt);
    assert.throws(
        () => beginOperation(expired.id, personal),
        /does not exist or has expired/,
    );

    const canceled = prepareOperation(personal, "delete", { messageIds: ["one"] }, {});
    assert.equal(cancelOperation(canceled.id, personal), true);
    assert.equal(cancelOperation(canceled.id, personal), false);
});

test("executing operations are not pruned while results are pending", () => {
    const operation = prepareOperation(personal, "move", { messageIds: ["one"], destinationFolderId: "archive" }, {});
    beginOperation(operation.id, personal);
    pruneOperations(Number.MAX_SAFE_INTEGER);
    assert.equal(getOperationStatus(operation.id, personal).state, "executing");
});

test("delivery failures cannot overwrite finalized operation results", () => {
    const operation = prepareOperation(personal, "delete", { messageIds: ["one"] }, {});
    beginOperation(operation.id, personal);
    finishOperation(operation.id, {
        results: [{ messageId: "one", status: "succeeded" }],
    });
    failOperation(operation.id, new Error("timeline unavailable"));

    const status = getOperationStatus(operation.id, personal);
    assert.equal(status.state, "completed");
    assert.ok(status.result?.results);
    assert.equal(status.result.results[0].status, "succeeded");
});

test("Graph request chunks never exceed twenty items", () => {
    const groups = chunks(Array.from({ length: 45 }, (_, index) => index));
    assert.deepEqual(groups.map((group) => group.length), [20, 20, 5]);
});

test("message summaries return only bounded metadata", () => {
    assert.deepEqual(
        messageSummary({
            id: "message-id",
            subject: "Subject",
            from: { emailAddress: { address: "sender@example.com" } },
            body: { content: "not returned" },
        }),
        {
            id: "message-id",
            conversationId: null,
            subject: "Subject",
            from: "sender@example.com",
            receivedDateTime: null,
            isRead: null,
            importance: null,
            bodyPreview: null,
            parentFolderId: null,
            hasAttachments: null,
        },
    );
});

test("pagination cursors are signed and bound to tool and account", () => {
    const codec = createCursorCodec(Buffer.alloc(32, 7));
    const cursor = codec.encode(
        "https://graph.microsoft.com/v1.0/me/messages?$skiptoken=secret",
        "mail-list",
        personal,
    );
    assert.ok(cursor);

    assert.equal(
        codec.decode(cursor, "mail-list", personal),
        "/me/messages?$skiptoken=secret",
    );
    assert.throws(
        () => codec.decode(cursor, "mail-search", personal),
        /does not belong/,
    );
    assert.throws(
        () => codec.decode(cursor, "mail-list", { ...personal, id: "other" }),
        /does not belong/,
    );
    assert.throws(
        () => codec.decode(`${cursor}x`, "mail-list", personal),
        /invalid/,
    );
});

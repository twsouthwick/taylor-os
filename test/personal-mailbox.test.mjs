import assert from "node:assert/strict";
import test from "node:test";
import { createMailboxSession, CursorSigner, GRAPH_ROOT } from "../.github/extensions/personal-mailbox/mailbox-core.mjs";

function createSession({ fetch = async () => new Response(null, { status: 204 }), now = 1_000 } = {}) {
  return createMailboxSession({
    fetch,
    now: () => now,
    sleep: async () => {},
    cursorSecret: "test-secret",
    storage: {
      rootDir: "/tmp/personal-mailbox-test",
      readToken: async () => ({ access_token: "test-access-token", expires_at: now + 300_000 }),
      writeToken: async () => {},
      deleteToken: async () => {},
    },
    config: {
      read: async (projector) => projector({ accounts: { accountA: { id: "accountA", alias: "personal" } } }),
      findAccount: async () => ({ id: "accountA", scopes: ["Mail.ReadWrite"] }),
      update: async () => {},
    },
  });
}

test("destructive batches require explicit session confirmation before Graph writes", async () => {
  const requests = [];
  const session = createSession({ fetch: async (url, options) => {
    requests.push({ url, options });
    return new Response(null, { status: 204 });
  } });
  await session.selectAccount("accountA");

  const pending = session.prepareBatch({
    accountId: "accountA",
    operations: [{ kind: "delete", messageId: "message-1" }],
  });

  await assert.rejects(
    session.executeBatch({ accountId: "accountA", confirmationId: pending.confirmationId }),
    /not confirmed/,
  );
  assert.equal(requests.length, 0);

  session.confirmBatch(pending.confirmationId);
  const result = await session.executeBatch({ accountId: "accountA", confirmationId: pending.confirmationId });
  assert.equal(requests.length, 1);
  assert.equal(result.outcomes[0].status, "success");
});

test("batch execution preserves per-item success, failure, and unknown outcomes", async () => {
  const responses = [
    new Response(null, { status: 204 }),
    new Response(JSON.stringify({ error: { message: "message is locked" } }), { status: 423, headers: { "content-type": "application/json" } }),
    new Error("connection reset after request"),
  ];
  const session = createSession({ fetch: async () => {
    const next = responses.shift();
    if (next instanceof Error) throw next;
    return next;
  } });
  await session.selectAccount("personal");
  const pending = session.prepareBatch({
    accountId: "accountA",
    operations: [
      { kind: "delete", messageId: "delete-me" },
      { kind: "move", messageId: "move-me", destinationFolderId: "folder-1" },
      { kind: "delete", messageId: "unknown-delete" },
    ],
  });
  session.confirmBatch(pending.confirmationId);

  const result = await session.executeBatch({ accountId: "accountA", confirmationId: pending.confirmationId });

  assert.deepEqual(result.outcomes.map((outcome) => outcome.status), ["success", "failed", "unknown"]);
  assert.match(result.outcomes[1].error, /message is locked/);
  assert.match(result.outcomes[2].error, /connection reset/);
});

test("pagination cursors are signed and bound to the selected account", async () => {
  const session = createSession({ fetch: async () => new Response(JSON.stringify({
    value: [{ id: "message-1" }],
    "@odata.nextLink": `${GRAPH_ROOT}/me/messages?$skiptoken=opaque`,
  }), { status: 200, headers: { "content-type": "application/json" } }) });
  await session.selectAccount("accountA");

  const page = await session.listMessages({ accountId: "accountA", top: 200 });
  assert.equal(page.messages[0].id, "message-1");
  assert.ok(page.cursor);

  await assert.rejects(
    session.listMessages({ accountId: "other-account", cursor: page.cursor }),
    /selected mailbox/,
  );

  const tampered = `${page.cursor.slice(0, -1)}x`;
  await assert.rejects(
    session.listMessages({ accountId: "accountA", cursor: tampered }),
    /signature is invalid/,
  );
});

test("cursor signer rejects cursors for another account before exposing nextLink", () => {
  const signer = new CursorSigner("secret");
  const cursor = signer.sign({ accountId: "accountA", nextLink: `${GRAPH_ROOT}/me/messages?$skiptoken=1`, issuedAt: 10 });
  assert.throws(() => signer.verify(cursor, { accountId: "accountB", now: 10 }), /different account/);
});

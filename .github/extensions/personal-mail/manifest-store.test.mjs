import assert from "node:assert/strict";
import test from "node:test";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { createManifestStore } from "./manifest-store.mjs";

const HERE = dirname(fileURLToPath(import.meta.url));
const KEY = Buffer.alloc(32, 7);
const OTHER_KEY = Buffer.alloc(32, 9);

/**
 * @param {Buffer} [key]
 */
async function freshStore(key = KEY) {
    const directory = await mkdtemp(join(HERE, "manifest-test-"));
    const store = createManifestStore({
        directory,
        keyProvider: async () => key,
    });
    return { directory, store };
}

/**
 * @param {string} batchId
 */
function sampleManifest(batchId) {
    return {
        version: 1,
        batchId,
        revision: 1,
        mailbox: { provider: "personal", alias: "work", accountId: "acct-1" },
        rows: [{ ref: "m1", id: "id-1", action: "Delete", status: "pending" }],
    };
}

test("manifest round-trips through encrypted storage", async () => {
    const { directory, store } = await freshStore();
    try {
        await store.create(sampleManifest("batch-one"));
        const loaded = await store.load("batch-one");
        assert.equal(loaded.batchId, "batch-one");
        assert.equal(loaded.rows[0].ref, "m1");

        // The file on disk is an encrypted envelope, not plaintext JSON.
        const raw = await readFile(join(directory, "batch-one.manifest"), "utf8");
        const envelope = JSON.parse(raw);
        assert.equal(envelope.alg, "aes-256-gcm");
        assert.ok(envelope.iv && envelope.tag && envelope.data);
        assert.equal(raw.includes("acct-1"), false);
        assert.equal(raw.includes("id-1"), false);
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

test("create rejects a duplicate batch and load rejects a missing batch", async () => {
    const { directory, store } = await freshStore();
    try {
        await store.create(sampleManifest("batch-dup"));
        await assert.rejects(() => store.create(sampleManifest("batch-dup")), /already exists/);
        await assert.rejects(() => store.load("no-such-batch"), /No manifest found/);
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

test("save bumps the revision only when expectedRevision matches (optimistic concurrency)", async () => {
    const { directory, store } = await freshStore();
    try {
        await store.create(sampleManifest("batch-rev"));
        const saved = await store.save({ ...sampleManifest("batch-rev"), extra: "a" }, 1);
        assert.equal(saved.revision, 2);

        // A stale writer that still expects revision 1 must be rejected.
        await assert.rejects(
            () => store.save({ ...sampleManifest("batch-rev"), extra: "b" }, 1),
            /revision changed/,
        );

        const reloaded = await store.load("batch-rev");
        assert.equal(reloaded.revision, 2);
        assert.equal(reloaded.extra, "a");
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

test("concurrent saves serialize the revision check", async () => {
    const { directory, store } = await freshStore();
    try {
        await store.create(sampleManifest("batch-race"));
        const writes = await Promise.allSettled([
            store.save({ ...sampleManifest("batch-race"), winner: "a" }, 1),
            store.save({ ...sampleManifest("batch-race"), winner: "b" }, 1),
        ]);
        assert.equal(
            writes.filter((result) => result.status === "fulfilled").length,
            1,
        );
        assert.equal(
            writes.filter((result) => result.status === "rejected").length,
            1,
        );
        const loaded = await store.load("batch-race");
        assert.equal(loaded.revision, 2);
        assert.ok(["a", "b"].includes(loaded.winner));
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

test("list returns stored batch ids and empty for a missing directory", async () => {
    const { directory, store } = await freshStore();
    try {
        assert.deepEqual(await store.list(), []);
        await store.create(sampleManifest("batch-a"));
        await store.create(sampleManifest("batch-b"));
        assert.deepEqual((await store.list()).sort(), ["batch-a", "batch-b"]);
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

test("a manifest cannot be decrypted with a different master key", async () => {
    const { directory, store } = await freshStore(KEY);
    try {
        await store.create(sampleManifest("batch-secure"));
        const wrongStore = createManifestStore({
            directory,
            keyProvider: async () => OTHER_KEY,
        });
        await assert.rejects(() => wrongStore.load("batch-secure"));
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

test("invalid batch ids are rejected", async () => {
    const { directory, store } = await freshStore();
    try {
        await assert.rejects(() => store.create(sampleManifest("bad id!")), /URL-safe/);
        await assert.rejects(() => store.load("../escape"), /URL-safe/);
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
});

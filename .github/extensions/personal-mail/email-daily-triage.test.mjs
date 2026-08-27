import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

test("daily triage is documented as part of the personal-mail factory set", () => {
    const source = readFileSync(
        new URL("./email-factories.mjs", import.meta.url),
        "utf8",
    );
    const readme = readFileSync(
        new URL("./README.md", import.meta.url),
        "utf8",
    );

    assert.match(source, /name:\s*"email-daily-triage"/);
    assert.match(readme, /email-daily-triage/);
});

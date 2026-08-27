import assert from "node:assert/strict";
import test from "node:test";
import {
    applyEmailCleanupRules,
    EMAIL_CLEANUP_RULES,
    emailCleanupRuleGuidance,
} from "./email-cleanup-rules.mjs";

const reviewedAt = "2026-08-27T00:00:00Z";
const generated = {
    action: "Keep",
    disposition: "Keep",
    attention: "Verify",
    priority: "High",
    protection: "SecurityAccount",
    confidence: "High",
    destinationPath: "Archive",
};

test("cleanup rules have stable unique identifiers and generated guidance", () => {
    assert.equal(
        new Set(EMAIL_CLEANUP_RULES.map((rule) => rule.id)).size,
        EMAIL_CLEANUP_RULES.length,
    );
    const guidance = emailCleanupRuleGuidance(reviewedAt).join("\n");
    for (const rule of EMAIL_CLEANUP_RULES) {
        assert.match(guidance, new RegExp(escapeRegExp(rule.guidance)));
        assert.match(guidance, new RegExp(escapeRegExp(rule.id)));
        assert.match(
            guidance,
            new RegExp(escapeRegExp(rule.matchers[0].senders[0])),
        );
    }
});

test("authoritative exact security rules protect active notices and expire old ones", () => {
    const active = applyEmailCleanupRules(
        {
            sender: "account-security-noreply@accountprotection.microsoft.com",
            subject: "New app(s) connected to your Microsoft account",
            receivedDateTime: "2026-08-20T00:00:00Z",
        },
        { ...generated, action: "Delete", disposition: "Delete" },
        reviewedAt,
    );
    const expired = applyEmailCleanupRules(
        {
            sender: "ACCOUNT-SECURITY-NOREPLY@ACCOUNTPROTECTION.MICROSOFT.COM",
            subject: "  New app(s) connected to your Microsoft account  ",
            receivedDateTime: "2026-01-01T00:00:00Z",
        },
        generated,
        reviewedAt,
    );

    assert.equal(active.classification.action, "Keep");
    assert.equal(active.classification.protection, "SecurityAccount");
    assert.equal(active.ruleId, "microsoft-app-access-notice");
    assert.equal(active.state, "active");
    assert.equal(expired.classification.action, "Delete");
    assert.equal(expired.classification.protection, "None");
    assert.equal(expired.classification.destinationPath, undefined);
    assert.equal(expired.ruleId, "microsoft-app-access-notice");
    assert.equal(expired.state, "expired");
});

test("lookalike security messages do not match authoritative rules", () => {
    for (const row of [
        {
            sender: "attacker@example.com",
            subject: "New app(s) connected to your Microsoft account",
            receivedDateTime: "2026-01-01T00:00:00Z",
        },
        {
            sender: "account-security-noreply@accountprotection.microsoft.com",
            subject: "Microsoft account password changed",
            receivedDateTime: "2026-01-01T00:00:00Z",
        },
    ]) {
        const result = applyEmailCleanupRules(row, generated, reviewedAt);
        assert.equal(result.classification, generated);
        assert.equal(result.ruleId, null);
    }
});

test("advisory pattern rules retain safety dimensions", () => {
    const result = applyEmailCleanupRules(
        {
            sender: "auto-reply@usps.com",
            subject: "USPS\u00ae Expected Delivery by Friday arriving by 9:00pm 123",
            receivedDateTime: "2026-01-01T00:00:00Z",
        },
        generated,
        reviewedAt,
    );

    assert.equal(result.classification.action, "Delete");
    assert.equal(result.classification.protection, "SecurityAccount");
    assert.equal(result.classification.attention, "Verify");
    assert.equal(result.classification.confidence, "High");
    assert.equal(result.ruleId, "usps-delivery-update");
    assert.equal(result.state, "expired");
});

/**
 * @param {string} value
 */
function escapeRegExp(value) {
    return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

// Declarative, mailbox-independent cleanup rules for recurring message types.
//
// Authoritative rules may bypass the normal classifier only when both sender
// and subject are exact allowlisted values. Pattern rules are advisory: they
// can recommend deletion, but retain the classifier's protection, attention,
// and confidence so the normal safety guard still has the final say.

const DAY_MS = 24 * 60 * 60 * 1000;

const ACTIVE_SECURITY = Object.freeze({
    action: "Keep",
    disposition: "Keep",
    attention: "Verify",
    priority: "High",
    protection: "SecurityAccount",
    confidence: "High",
});

const EXPIRED_SECURITY = Object.freeze({
    action: "Delete",
    disposition: "Delete",
    attention: "None",
    priority: "Low",
    protection: "None",
    confidence: "High",
});

const ADVISORY_DELETE = Object.freeze({
    action: "Delete",
    disposition: "Delete",
    priority: "Low",
});

/**
 * @typedef {Object} RuleMatcher
 * @property {string[]} senders Exact sender addresses. Required.
 * @property {string[]} [subjects] Exact normalized subjects.
 * @property {RegExp[]} [subjectPatterns] Fully anchored subject patterns.
 */

/**
 * @typedef {Object} CleanupRule
 * @property {string} id
 * @property {string} description
 * @property {number} retentionDays
 * @property {"authoritative"|"advisory"} mode
 * @property {RuleMatcher[]} matchers
 * @property {Record<string, unknown>|null} activeOverride
 * @property {Record<string, unknown>} expiredOverride
 * @property {string} guidance
 */

/** @type {readonly CleanupRule[]} */
export const EMAIL_CLEANUP_RULES = Object.freeze([
    {
        id: "microsoft-single-use-code",
        description: "Microsoft account single-use authentication codes",
        retentionDays: 7,
        mode: "authoritative",
        matchers: [
            {
                senders: ["account-security-noreply@accountprotection.microsoft.com"],
                subjects: ["Your single-use code"],
            },
        ],
        activeOverride: ACTIVE_SECURITY,
        expiredOverride: EXPIRED_SECURITY,
        guidance:
            "Microsoft single-use codes: keep and verify for 7 days, then delete as expired.",
    },
    {
        id: "microsoft-app-access-notice",
        description: "Routine Microsoft account app-access and sign-in notices",
        retentionDays: 30,
        mode: "authoritative",
        matchers: [
            {
                senders: ["account-security-noreply@accountprotection.microsoft.com"],
                subjects: [
                    "New app(s) connected to your Microsoft account",
                    "You can now use app notifications to sign in",
                    "New sign-in detected for your Microsoft account",
                ],
            },
        ],
        activeOverride: ACTIVE_SECURITY,
        expiredOverride: EXPIRED_SECURITY,
        guidance:
            "Routine Microsoft app-access and sign-in notices: keep and verify for 30 days, then delete.",
    },
    {
        id: "microsoft-security-info-change",
        description: "Microsoft account security-info change notices",
        retentionDays: 90,
        mode: "authoritative",
        matchers: [
            {
                senders: ["account-security-noreply@accountprotection.microsoft.com"],
                subjects: ["Microsoft account security info was added"],
            },
        ],
        activeOverride: ACTIVE_SECURITY,
        expiredOverride: EXPIRED_SECURITY,
        guidance:
            "Microsoft security-info-added notices: keep and verify for 90 days, then delete.",
    },
    {
        id: "allowlisted-authentication-code",
        description: "Expired authentication codes from exact known senders",
        retentionDays: 7,
        mode: "authoritative",
        matchers: [
            {
                senders: ["noreply@google.com"],
                subjects: ["Google Verification Code"],
            },
            {
                senders: ["xfinity@account.xfinity.com"],
                subjects: ["Verification code for your Xfinity account"],
            },
            {
                senders: ["no-reply@doordash.com"],
                subjects: ["Your verification code"],
            },
            {
                senders: ["noreply@hrblock.com"],
                subjects: [
                    "Here's your H&R Block security code",
                    "Here\u2019s your H&R Block security code",
                ],
            },
            {
                senders: ["no-reply@sheetmusicplus.com"],
                subjects: ["Confirm Your Login to Sheet Music Plus"],
            },
            {
                senders: ["no-reply@dancestudio-pro.com"],
                subjects: ["Ensemble Ballet Theatre - Password Reset"],
            },
        ],
        activeOverride: ACTIVE_SECURITY,
        expiredOverride: EXPIRED_SECURITY,
        guidance:
            "Exact allowlisted authentication codes: keep and verify for 7 days, then delete.",
    },
    {
        id: "pattern-authentication-code",
        description: "Variable-subject authentication codes from exact known senders",
        retentionDays: 7,
        mode: "advisory",
        matchers: [
            {
                senders: ["noreply@tesla.com"],
                subjectPatterns: [/^email verification code: \d+$/i],
            },
            {
                senders: ["expedia@eg.expedia.com"],
                subjectPatterns: [/^your secure code is \d+ - never share this$/i],
            },
        ],
        activeOverride: null,
        expiredOverride: ADVISORY_DELETE,
        guidance:
            "Variable authentication-code subjects may be deleted after 7 days only when otherwise unprotected and high-confidence.",
    },
    {
        id: "usps-delivery-update",
        description: "Expired USPS expected-delivery notifications",
        retentionDays: 14,
        mode: "advisory",
        matchers: [
            {
                senders: ["auto-reply@usps.com"],
                subjectPatterns: [/^usps\u00ae expected delivery(?: by| on).+$/i],
            },
        ],
        activeOverride: null,
        expiredOverride: ADVISORY_DELETE,
        guidance:
            "USPS expected-delivery notifications may be deleted 14 days after receipt when otherwise safe.",
    },
    {
        id: "audible-credit-summary",
        description: "Recurring Audible credit-balance summaries",
        retentionDays: 30,
        mode: "advisory",
        matchers: [
            {
                senders: ["do-not-reply@audible.com"],
                subjectPatterns: [/^you've got \d+ credits!$/i],
            },
        ],
        activeOverride: null,
        expiredOverride: ADVISORY_DELETE,
        guidance:
            "Recurring Audible credit summaries may be deleted after 30 days when otherwise safe.",
    },
    {
        id: "premera-feedback-survey",
        description: "Recurring Premera feedback survey requests",
        retentionDays: 30,
        mode: "authoritative",
        matchers: [
            {
                senders: ["premera_member_feedback@mail.premeramarketresearch.com"],
                subjects: [
                    "Premera requests your feedback",
                    "Reminder: Premera requests your feedback",
                ],
            },
        ],
        activeOverride: null,
        expiredOverride: {
            ...ADVISORY_DELETE,
            attention: "None",
            protection: "None",
            confidence: "High",
        },
        guidance: "Premera feedback surveys may be deleted after 30 days.",
    },
]);

validateRules(EMAIL_CLEANUP_RULES);

/**
 * Apply at most one matching cleanup rule. Ambiguous matches fail closed rather
 * than silently selecting a more aggressive rule.
 *
 * @param {{sender: string|null, subject: string, receivedDateTime: string}} row
 * @param {Record<string, any>} classification
 * @param {string|undefined} reviewedAt
 * @returns {{classification: Record<string, any>, ruleId: string|null, state: "active"|"expired"|null}}
 */
export function applyEmailCleanupRules(row, classification, reviewedAt) {
    const receivedMs = Date.parse(row.receivedDateTime);
    const reviewedMs = Date.parse(reviewedAt ?? "");
    if (!Number.isFinite(receivedMs) || !Number.isFinite(reviewedMs)) {
        return { classification, ruleId: null, state: null };
    }

    const matches = EMAIL_CLEANUP_RULES.filter((rule) => ruleMatches(rule, row));
    if (matches.length > 1) {
        throw new Error(
            `Message matches multiple cleanup rules: ${matches.map((rule) => rule.id).join(", ")}.`,
        );
    }
    const rule = matches[0];
    if (!rule) {
        return { classification, ruleId: null, state: null };
    }

    const state =
        reviewedMs - receivedMs >= rule.retentionDays * DAY_MS ? "expired" : "active";
    const configuredOverride =
        state === "expired" ? rule.expiredOverride : rule.activeOverride;
    const override =
        rule.mode === "advisory" && configuredOverride
            ? advisoryOverride(configuredOverride)
            : configuredOverride;
    if (!override) {
        return { classification, ruleId: rule.id, state };
    }
    const { destinationPath: _destinationPath, ...withoutDestination } = classification;
    return {
        classification: { ...withoutDestination, ...override },
        ruleId: rule.id,
        state,
    };
}

/**
 * Generate classifier guidance from the same rule table used by enforcement.
 *
 * @param {string} reviewedAt
 * @returns {string[]}
 */
export function emailCleanupRuleGuidance(reviewedAt) {
    return [
        `Review timestamp: ${reviewedAt}. Apply these recurring-message policies:`,
        ...EMAIL_CLEANUP_RULES.map(
            (rule) =>
                `- ${rule.id}: ${rule.matchers.map(describeMatcher).join(" OR ")}. ${rule.guidance}`,
        ),
        "- Subjects not covered by these exact sender-bound rules use the normal safety policy.",
    ];
}

/**
 * Advisory rules may influence disposition and priority, but never weaken the
 * dimensions used by the deletion safety guard.
 *
 * @param {Record<string, unknown>} override
 */
function advisoryOverride(override) {
    return Object.fromEntries(
        Object.entries(override).filter(([key]) =>
            ["action", "disposition", "priority"].includes(key),
        ),
    );
}

/**
 * @param {RuleMatcher} matcher
 */
function describeMatcher(matcher) {
    const sender = `sender is ${matcher.senders.join(" or ")}`;
    const subjectParts = [];
    if (matcher.subjects?.length) {
        subjectParts.push(
            `subject is exactly ${matcher.subjects.map((subject) => JSON.stringify(subject)).join(" or ")}`,
        );
    }
    if (matcher.subjectPatterns?.length) {
        subjectParts.push(
            `subject matches ${matcher.subjectPatterns.map((pattern) => `/${pattern.source}/${pattern.flags}`).join(" or ")}`,
        );
    }
    return `${sender} and ${subjectParts.join(" or ")}`;
}

/**
 * @param {CleanupRule} rule
 * @param {{sender: string|null, subject: string}} row
 */
function ruleMatches(rule, row) {
    const sender = normalize(row.sender);
    const subject = normalize(row.subject);
    return rule.matchers.some((matcher) => {
        if (!matcher.senders.some((candidate) => normalize(candidate) === sender)) {
            return false;
        }
        if (matcher.subjects?.some((candidate) => normalize(candidate) === subject)) {
            return true;
        }
        return matcher.subjectPatterns?.some((pattern) => pattern.test(subject)) ?? false;
    });
}

/**
 * @param {string|null|undefined} value
 */
function normalize(value) {
    return String(value ?? "").trim().toLowerCase().replace(/\s+/g, " ");
}

/**
 * @param {readonly CleanupRule[]} rules
 */
function validateRules(rules) {
    const ids = new Set();
    const exactMatches = new Set();
    for (const rule of rules) {
        if (!rule.id || ids.has(rule.id)) {
            throw new Error(`Cleanup rule IDs must be non-empty and unique: "${rule.id}".`);
        }
        ids.add(rule.id);
        if (!Number.isFinite(rule.retentionDays) || rule.retentionDays <= 0) {
            throw new Error(`Cleanup rule "${rule.id}" has an invalid retentionDays value.`);
        }
        if (!["authoritative", "advisory"].includes(rule.mode)) {
            throw new Error(`Cleanup rule "${rule.id}" has an invalid mode.`);
        }
        if (
            rule.mode === "advisory" &&
            [rule.activeOverride, rule.expiredOverride]
                .filter((override) => override !== null)
                .some((override) =>
                    ["attention", "protection", "confidence"].some((key) =>
                        Object.hasOwn(override, key),
                    ),
                )
        ) {
            throw new Error(
                `Advisory cleanup rule "${rule.id}" cannot override safety dimensions.`,
            );
        }
        if (rule.matchers.length === 0) {
            throw new Error(`Cleanup rule "${rule.id}" must define at least one matcher.`);
        }
        for (const matcher of rule.matchers) {
            if (
                matcher.senders.length === 0 ||
                matcher.senders.some((sender) => !normalize(sender).includes("@"))
            ) {
                throw new Error(`Cleanup rule "${rule.id}" must use exact sender addresses.`);
            }
            if (!(matcher.subjects?.length || matcher.subjectPatterns?.length)) {
                throw new Error(`Cleanup rule "${rule.id}" must constrain the subject.`);
            }
            if (rule.mode === "authoritative" && matcher.subjectPatterns?.length) {
                throw new Error(
                    `Authoritative cleanup rule "${rule.id}" cannot use subject patterns.`,
                );
            }
            for (const pattern of matcher.subjectPatterns ?? []) {
                if (!pattern.source.startsWith("^") || !pattern.source.endsWith("$")) {
                    throw new Error(
                        `Cleanup rule "${rule.id}" subject patterns must be fully anchored.`,
                    );
                }
            }
            for (const sender of matcher.senders) {
                for (const subject of matcher.subjects ?? []) {
                    const key = `${normalize(sender)}\n${normalize(subject)}`;
                    if (exactMatches.has(key)) {
                        throw new Error(
                            `Cleanup rule "${rule.id}" duplicates an exact sender/subject match.`,
                        );
                    }
                    exactMatches.add(key);
                }
            }
        }
    }
}

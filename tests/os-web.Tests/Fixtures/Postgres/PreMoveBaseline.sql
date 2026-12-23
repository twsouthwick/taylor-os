-- Frozen EF 11.0.1 baseline scripts from ed63acab7cc55d80e3f8de8e4d74bc986d3f3aa9, before the migrations moved.
-- Keep the original schema and history here; do not regenerate this fixture from the current contexts.
-- Mail index SQL has a statement terminator so its original DDL can run in a batch.

-- platform
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('"__EFMigrationsHistory"') IS NULL THEN
        BEGIN
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
CREATE TABLE data_protection_keys (
    "FriendlyName" character varying(256) NOT NULL,
    "Xml" text NOT NULL,
    CONSTRAINT "PK_data_protection_keys" PRIMARY KEY ("FriendlyName")
);

CREATE TABLE owners (
    "Id" uuid NOT NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_owners" PRIMARY KEY ("Id")
);

CREATE TABLE account_connections (
    "OwnerId" uuid NOT NULL,
    "Alias" character varying(64) NOT NULL,
    "Provider" character varying(32) NOT NULL,
    "DisplayName" character varying(256),
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    "LastUsedAtUtc" timestamp with time zone,
    CONSTRAINT "PK_account_connections" PRIMARY KEY ("OwnerId", "Alias"),
    CONSTRAINT "FK_account_connections_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE app_users (
    "OwnerId" uuid NOT NULL,
    "Issuer" character varying(512) COLLATE "C" NOT NULL,
    "Subject" character varying(255) COLLATE "C" NOT NULL,
    "Email" character varying(320),
    CONSTRAINT "PK_app_users" PRIMARY KEY ("OwnerId"),
    CONSTRAINT "FK_app_users_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE connection_cache_generations (
    "OwnerId" uuid NOT NULL,
    "ConnectionId" character varying(64) NOT NULL,
    "Generation" bigint NOT NULL,
    CONSTRAINT "PK_connection_cache_generations" PRIMARY KEY ("OwnerId", "ConnectionId"),
    CONSTRAINT "FK_connection_cache_generations_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE connected_accounts (
    "OwnerId" uuid NOT NULL,
    "Provider" character varying(32) NOT NULL,
    "ProviderAccountId" character varying(255) COLLATE "C" NOT NULL,
    "ConnectionId" character varying(64) NOT NULL,
    "Revision" uuid NOT NULL,
    "ProtectedTokens" bytea NOT NULL,
    "Access" integer NOT NULL,
    CONSTRAINT "PK_connected_accounts" PRIMARY KEY ("OwnerId", "Provider", "ProviderAccountId"),
    CONSTRAINT "FK_connected_accounts_account_connections_OwnerId_ConnectionId" FOREIGN KEY ("OwnerId", "ConnectionId") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_app_users_Issuer_Subject" ON app_users ("Issuer", "Subject");

CREATE UNIQUE INDEX "IX_connected_accounts_OwnerId_ConnectionId" ON connected_accounts ("OwnerId", "ConnectionId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261223013508_InitialCreate', '11.0.1');

COMMIT;
-- Jobs
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('jobs.__ef_migrations_jobs') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'jobs') THEN
        CREATE SCHEMA jobs;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS jobs.__ef_migrations_jobs (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_jobs" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'jobs') THEN
        CREATE SCHEMA jobs;
    END IF;
END $EF$;

CREATE TABLE jobs.jobs (
    "Id" uuid NOT NULL,
    "ExecutionId" uuid NOT NULL,
    "Sequence" bigint GENERATED ALWAYS AS IDENTITY,
    "OwnerId" uuid NOT NULL,
    "ConnectionAlias" character varying(64),
    "Kind" character varying(32) NOT NULL,
    "Lane" character varying(64) NOT NULL,
    "IdempotencyKey" character varying(128) NOT NULL,
    "Payload" jsonb NOT NULL,
    "ProtectedInput" text,
    "Status" character varying(32) NOT NULL,
    "Attempts" integer NOT NULL,
    "ReplaySafe" boolean NOT NULL,
    "Progress" integer NOT NULL,
    "Checkpoint" integer NOT NULL,
    "Message" text NOT NULL,
    "Result" jsonb,
    "Error" text,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "AvailableAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    "LeaseUntil" timestamp with time zone,
    "LeaseToken" uuid,
    "CancelRequested" boolean NOT NULL,
    CONSTRAINT "PK_jobs" PRIMARY KEY ("Id"),
    CONSTRAINT "AK_jobs_OwnerId_Id" UNIQUE ("OwnerId", "Id"),
    CONSTRAINT "FK_jobs_account_connections_OwnerId_ConnectionAlias" FOREIGN KEY ("OwnerId", "ConnectionAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE,
    CONSTRAINT "FK_jobs_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE jobs.job_request_aliases (
    "OwnerId" uuid NOT NULL,
    "IdempotencyKey" character varying(128) NOT NULL,
    "JobId" uuid NOT NULL,
    CONSTRAINT "PK_job_request_aliases" PRIMARY KEY ("OwnerId", "IdempotencyKey"),
    CONSTRAINT "FK_job_request_aliases_jobs_JobId" FOREIGN KEY ("JobId") REFERENCES jobs.jobs ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_job_request_aliases_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_job_request_aliases_JobId" ON jobs.job_request_aliases ("JobId");

CREATE INDEX "IX_jobs_CompletedAt" ON jobs.jobs ("CompletedAt") WHERE  "CompletedAt" IS NOT NULL ;

CREATE INDEX "IX_jobs_LeaseUntil" ON jobs.jobs ("LeaseUntil") WHERE  "Status" = 'Running' ;

CREATE INDEX "IX_jobs_OwnerId_ConnectionAlias" ON jobs.jobs ("OwnerId", "ConnectionAlias");

CREATE UNIQUE INDEX "IX_jobs_OwnerId_IdempotencyKey" ON jobs.jobs ("OwnerId", "IdempotencyKey");

CREATE INDEX "IX_jobs_OwnerId_Lane_Sequence" ON jobs.jobs ("OwnerId", "Lane", "Sequence") WHERE  "Status" IN ('Queued', 'Running') ;

CREATE INDEX "IX_jobs_OwnerId_UpdatedAt" ON jobs.jobs ("OwnerId", "UpdatedAt");

CREATE INDEX "IX_jobs_Sequence" ON jobs.jobs ("Sequence") WHERE  "Status" IN ('Queued', 'Running') ;

INSERT INTO jobs.__ef_migrations_jobs ("MigrationId", "ProductVersion")
VALUES ('20261223013511_InitialCreate', '11.0.1');

COMMIT;
-- AI
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('ai.__ef_migrations_ai') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'ai') THEN
        CREATE SCHEMA ai;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS ai.__ef_migrations_ai (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_ai" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'ai') THEN
        CREATE SCHEMA ai;
    END IF;
END $EF$;

CREATE TABLE ai.copilot_sessions (
    "Id" uuid NOT NULL,
    "OwnerId" uuid NOT NULL,
    "JobId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "Agent" character varying(128) NOT NULL,
    "Model" character varying(128),
    "Status" character varying(16) NOT NULL,
    "StartedAtUtc" timestamp with time zone NOT NULL,
    "EndedAtUtc" timestamp with time zone,
    CONSTRAINT "PK_copilot_sessions" PRIMARY KEY ("Id"),
    CONSTRAINT "AK_copilot_sessions_OwnerId_Id" UNIQUE ("OwnerId", "Id"),
    CONSTRAINT "FK_copilot_sessions_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE ai.copilot_session_events (
    "SessionId" uuid NOT NULL,
    "Sequence" bigint NOT NULL,
    "OwnerId" uuid NOT NULL,
    "Type" character varying(32) NOT NULL,
    "TimestampUtc" timestamp with time zone NOT NULL,
    "Payload" text NOT NULL,
    CONSTRAINT "PK_copilot_session_events" PRIMARY KEY ("SessionId", "Sequence"),
    CONSTRAINT "CK_copilot_session_events_Sequence" CHECK ( "Sequence" > 0 ),
    CONSTRAINT "FK_copilot_session_events_copilot_sessions_OwnerId_SessionId" FOREIGN KEY ("OwnerId", "SessionId") REFERENCES ai.copilot_sessions ("OwnerId", "Id") ON DELETE CASCADE
);

CREATE INDEX "IX_copilot_session_events_OwnerId_SessionId" ON ai.copilot_session_events ("OwnerId", "SessionId");

CREATE INDEX "IX_copilot_sessions_EndedAtUtc" ON ai.copilot_sessions ("EndedAtUtc") WHERE  "EndedAtUtc" IS NOT NULL ;

CREATE INDEX "IX_copilot_sessions_JobId_Attempt" ON ai.copilot_sessions ("JobId", "Attempt");

CREATE INDEX "IX_copilot_sessions_OwnerId_JobId" ON ai.copilot_sessions ("OwnerId", "JobId");

CREATE INDEX "IX_copilot_sessions_OwnerId_StartedAtUtc" ON ai.copilot_sessions ("OwnerId", "StartedAtUtc");

ALTER TABLE ai.copilot_sessions ADD CONSTRAINT "FK_copilot_sessions_jobs_OwnerId_JobId" FOREIGN KEY ("OwnerId", "JobId") REFERENCES jobs.jobs ("OwnerId", "Id") ON DELETE CASCADE;

INSERT INTO ai.__ef_migrations_ai ("MigrationId", "ProductVersion")
VALUES ('20261223013519_InitialCreate', '11.0.1');

COMMIT;
-- Agents
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('agents.__ef_migrations_agents') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'agents') THEN
        CREATE SCHEMA agents;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS agents.__ef_migrations_agents (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_agents" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'agents') THEN
        CREATE SCHEMA agents;
    END IF;
END $EF$;

CREATE TABLE agents.agent_schedules (
    "OwnerId" uuid NOT NULL,
    "Id" uuid NOT NULL,
    "Revision" integer NOT NULL,
    "AgentId" character varying(160) NOT NULL,
    "AgentVersion" character varying(128),
    "CronExpression" character varying(120) NOT NULL,
    "TimeZoneId" character varying(64) NOT NULL,
    "Enabled" boolean NOT NULL,
    "ProtectedConfiguration" text NOT NULL,
    "NextDueUtc" timestamp with time zone,
    "LastDueUtc" timestamp with time zone,
    "LastDispatchedDueUtc" timestamp with time zone,
    "LastJobId" uuid,
    "LastErrorCode" character varying(64),
    "LastError" character varying(400),
    CONSTRAINT "PK_agent_schedules" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_agent_schedules_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE agents.private_agent_definitions (
    "OwnerId" uuid NOT NULL,
    "Id" uuid NOT NULL,
    "CurrentRevision" integer NOT NULL,
    "Archived" boolean NOT NULL,
    CONSTRAINT "PK_private_agent_definitions" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_private_agent_definitions_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE agents.private_agent_revisions (
    "OwnerId" uuid NOT NULL,
    "DefinitionId" uuid NOT NULL,
    "Version" integer NOT NULL,
    "ProtectedConfiguration" text NOT NULL,
    CONSTRAINT "PK_private_agent_revisions" PRIMARY KEY ("OwnerId", "DefinitionId", "Version"),
    CONSTRAINT "FK_private_agent_revisions_private_agent_definitions_OwnerId_D~" FOREIGN KEY ("OwnerId", "DefinitionId") REFERENCES agents.private_agent_definitions ("OwnerId", "Id") ON DELETE CASCADE
);

CREATE INDEX "IX_agent_schedules_Enabled_NextDueUtc" ON agents.agent_schedules ("Enabled", "NextDueUtc");

CREATE UNIQUE INDEX "IX_agent_schedules_Id" ON agents.agent_schedules ("Id");

CREATE INDEX "IX_agent_schedules_OwnerId_AgentId" ON agents.agent_schedules ("OwnerId", "AgentId");

INSERT INTO agents.__ef_migrations_agents ("MigrationId", "ProductVersion")
VALUES ('20261223013522_InitialCreate', '11.0.1');

COMMIT;
-- Calendar
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('calendar.__ef_migrations_calendar') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'calendar') THEN
        CREATE SCHEMA calendar;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS calendar.__ef_migrations_calendar (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_calendar" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'calendar') THEN
        CREATE SCHEMA calendar;
    END IF;
END $EF$;

CREATE TABLE calendar.change_plans (
    "OwnerId" uuid NOT NULL,
    "PreviewId" uuid NOT NULL,
    "ConnectionAlias" character varying(64) NOT NULL,
    "Expires" timestamp with time zone NOT NULL,
    "ProtectedPlan" bytea NOT NULL,
    CONSTRAINT "PK_change_plans" PRIMARY KEY ("OwnerId", "PreviewId"),
    CONSTRAINT "FK_change_plans_account_connections_OwnerId_ConnectionAlias" FOREIGN KEY ("OwnerId", "ConnectionAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE calendar.settings (
    "OwnerId" uuid NOT NULL,
    "ConnectionAlias" character varying(64) NOT NULL,
    "ExcludedCalendarIds" jsonb,
    "AgentSelectionRevisions" jsonb,
    "SyncedAt" timestamp with time zone,
    CONSTRAINT "PK_settings" PRIMARY KEY ("OwnerId", "ConnectionAlias"),
    CONSTRAINT "FK_settings_account_connections_OwnerId_ConnectionAlias" FOREIGN KEY ("OwnerId", "ConnectionAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE INDEX "IX_change_plans_Expires" ON calendar.change_plans ("Expires");

CREATE INDEX "IX_change_plans_OwnerId_ConnectionAlias" ON calendar.change_plans ("OwnerId", "ConnectionAlias");

INSERT INTO calendar.__ef_migrations_calendar ("MigrationId", "ProductVersion")
VALUES ('20261223013524_InitialCreate', '11.0.1');

COMMIT;
-- Mail
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('mail.__ef_migrations_mail') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'mail') THEN
        CREATE SCHEMA mail;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS mail.__ef_migrations_mail (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_mail" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'mail') THEN
        CREATE SCHEMA mail;
    END IF;
END $EF$;

CREATE EXTENSION IF NOT EXISTS vector CASCADE;

CREATE TABLE mail.cleanup_instructions (
    "OwnerId" uuid NOT NULL,
    "Id" uuid NOT NULL,
    "MailboxAlias" character varying(64),
    "Name" character varying(80) NOT NULL,
    "Text" character varying(1000) NOT NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_cleanup_instructions" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_cleanup_instructions_account_connections_OwnerId_MailboxAli~" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE,
    CONSTRAINT "FK_cleanup_instructions_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE mail.cleanup_plans (
    "OwnerId" uuid NOT NULL,
    "Id" uuid NOT NULL,
    "Source" character varying(32) NOT NULL DEFAULT 'Suggestions',
    "MailboxAlias" character varying(64) NOT NULL,
    "Provider" character varying(32) NOT NULL,
    "GrantRevision" uuid NOT NULL,
    "Status" character varying(32) NOT NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    "ExpiresAtUtc" timestamp with time zone NOT NULL,
    "ConfirmedAtUtc" timestamp with time zone,
    "ApplyJobId" uuid,
    "Digest" character varying(64) NOT NULL,
    "Omitted" integer NOT NULL,
    "SemanticModel" character varying(256),
    "SimilarityThreshold" double precision,
    CONSTRAINT "PK_cleanup_plans" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_cleanup_plans_account_connections_OwnerId_MailboxAlias" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.inbox_messages (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "ProviderMessageId" character varying(512) COLLATE "C" NOT NULL,
    "FolderId" character varying(512) COLLATE "C",
    "FolderName" character varying(256),
    "PendingFolderHandoff" boolean NOT NULL,
    "Sender" character varying(256) NOT NULL,
    "SenderKey" character varying(256) COLLATE "C" NOT NULL,
    "Subject" character varying(512) NOT NULL,
    "Preview" text,
    "ReceivedAtUtc" timestamp with time zone NOT NULL,
    "IsRead" boolean NOT NULL,
    "FirstSeenAtUtc" timestamp with time zone NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    "HandledAtUtc" timestamp with time zone,
    "ConversationId" character varying(512) COLLATE "C",
    "ContentVersion" integer NOT NULL,
    "Triage" text,
    "TriageStale" boolean NOT NULL,
    "TriageNeedsYouGrant" uuid,
    "Attention" character varying(32),
    "Suggestion" character varying(32),
    "ClassificationRationale" text,
    "ClassifiedAtUtc" timestamp with time zone,
    CONSTRAINT "PK_inbox_messages" PRIMARY KEY ("OwnerId", "MailboxAlias", "ProviderMessageId"),
    CONSTRAINT "FK_inbox_messages_account_connections_OwnerId_MailboxAlias" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.inbox_sender_preferences (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "SenderKey" character varying(256) COLLATE "C" NOT NULL,
    "KeepAlways" boolean NOT NULL,
    "ApprovedCleanups" integer NOT NULL,
    "DeclinedCleanups" integer NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_inbox_sender_preferences" PRIMARY KEY ("OwnerId", "MailboxAlias", "SenderKey"),
    CONSTRAINT "FK_inbox_sender_preferences_account_connections_OwnerId_Mailbo~" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.inbox_sync_states (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "Cursor" text,
    "Status" character varying(32) NOT NULL,
    "LastAttemptAtUtc" timestamp with time zone,
    "LastSuccessAtUtc" timestamp with time zone,
    "LastError" character varying(256),
    "CursorResets" integer NOT NULL,
    CONSTRAINT "PK_inbox_sync_states" PRIMARY KEY ("OwnerId", "MailboxAlias"),
    CONSTRAINT "FK_inbox_sync_states_account_connections_OwnerId_MailboxAlias" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.inbox_triage_states (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "GrantRevision" uuid NOT NULL,
    "ConsentId" uuid,
    "SyncId" uuid,
    "SweepId" uuid,
    "CompletedSyncId" uuid,
    "AfterThread" character varying(514),
    "ReportId" uuid,
    "Revision" uuid NOT NULL,
    "ReportedAtUtc" timestamp with time zone,
    "LastCompleteAtUtc" timestamp with time zone,
    "SweepError" character varying(256),
    "LastError" character varying(256),
    "Corrections" text,
    CONSTRAINT "PK_inbox_triage_states" PRIMARY KEY ("OwnerId", "MailboxAlias"),
    CONSTRAINT "FK_inbox_triage_states_account_connections_OwnerId_MailboxAlias" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.mailbox_selections (
    "OwnerId" uuid NOT NULL,
    "ConnectionAlias" character varying(64) NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_mailbox_selections" PRIMARY KEY ("OwnerId"),
    CONSTRAINT "FK_mailbox_selections_account_connections_OwnerId_ConnectionAl~" FOREIGN KEY ("OwnerId", "ConnectionAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.message_action_item_states (
    "OwnerId" uuid NOT NULL,
    "ItemKey" character varying(64) COLLATE "C" NOT NULL,
    "State" character varying(16) NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    "MissingSinceUtc" timestamp with time zone,
    CONSTRAINT "PK_message_action_item_states" PRIMARY KEY ("OwnerId", "ItemKey"),
    CONSTRAINT "FK_message_action_item_states_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE mail.message_digest_threads (
    "OwnerId" uuid NOT NULL,
    "ThreadKey" character varying(256) COLLATE "C" NOT NULL,
    "ConnectionAlias" character varying(64) NOT NULL,
    "ContentHash" character varying(64) NOT NULL,
    "Model" character varying(256) NOT NULL,
    "PromptVersion" character varying(32) NOT NULL,
    "Subject" text NOT NULL,
    "Summary" text NOT NULL,
    "NeedsYou" boolean NOT NULL,
    "LatestActivityUtc" timestamp with time zone NOT NULL,
    "SummarizedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_message_digest_threads" PRIMARY KEY ("OwnerId", "ThreadKey"),
    CONSTRAINT "FK_message_digest_threads_account_connections_OwnerId_Connecti~" FOREIGN KEY ("OwnerId", "ConnectionAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.message_digests (
    "OwnerId" uuid NOT NULL,
    "JobId" uuid NOT NULL,
    "Model" character varying(256) NOT NULL,
    "PromptVersion" character varying(32) NOT NULL,
    "GeneratedAtUtc" timestamp with time zone NOT NULL,
    "Topics" text NOT NULL,
    "OmittedThreads" integer NOT NULL,
    CONSTRAINT "PK_message_digests" PRIMARY KEY ("OwnerId"),
    CONSTRAINT "FK_message_digests_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE mail.prepared_mailbox_operations (
    "OwnerId" uuid NOT NULL,
    "OperationId" character varying(64) NOT NULL,
    "Type" character varying(32) NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "Folder" character varying(256) NOT NULL,
    "MessageIds" text NOT NULL,
    "DestinationFolderId" text,
    "TargetFolderId" text,
    "ExpiresAtUtc" timestamp with time zone NOT NULL,
    "Summary" character varying(1024) NOT NULL,
    "Status" character varying(32) NOT NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL,
    "ConnectionRevision" uuid,
    CONSTRAINT "PK_prepared_mailbox_operations" PRIMARY KEY ("OwnerId", "OperationId"),
    CONSTRAINT "FK_prepared_mailbox_operations_account_connections" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.watched_folders (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "FolderId" character varying(512) COLLATE "C" NOT NULL,
    "DisplayName" character varying(256) NOT NULL,
    "WatchedAtUtc" timestamp with time zone NOT NULL,
    "WatchId" uuid NOT NULL,
    "Cursor" text,
    "Status" character varying(32) NOT NULL,
    "LastAttemptAtUtc" timestamp with time zone,
    "LastSuccessAtUtc" timestamp with time zone,
    "LastError" character varying(256),
    "CursorResets" integer NOT NULL,
    CONSTRAINT "PK_watched_folders" PRIMARY KEY ("OwnerId", "MailboxAlias", "FolderId"),
    CONSTRAINT "FK_watched_folders_account_connections_OwnerId_MailboxAlias" FOREIGN KEY ("OwnerId", "MailboxAlias") REFERENCES account_connections ("OwnerId", "Alias") ON DELETE CASCADE
);

CREATE TABLE mail.cleanup_plan_items (
    "OwnerId" uuid NOT NULL,
    "PlanId" uuid NOT NULL,
    "ProviderMessageId" character varying(512) COLLATE "C" NOT NULL,
    "ContentVersion" integer NOT NULL,
    "SourceFolderId" character varying(512) COLLATE "C",
    "SourceFolderName" character varying(256),
    "Action" character varying(32) NOT NULL,
    "DestinationId" character varying(64) NOT NULL,
    "GroupKey" character varying(32) NOT NULL,
    "SenderKey" character varying(256) COLLATE "C" NOT NULL,
    "Sender" character varying(256) NOT NULL,
    "Subject" character varying(512) NOT NULL,
    "ReceivedAtUtc" timestamp with time zone NOT NULL,
    "Similarity" double precision,
    "Reason" character varying(200),
    "Excluded" boolean NOT NULL,
    "Declined" boolean NOT NULL,
    "Outcome" character varying(32),
    "OutcomeReason" character varying(256),
    "UnsubscribeStatus" character varying(32),
    "UnsubscribeEndpointProtected" text,
    "UnsubscribeDomain" character varying(253),
    "UnsubscribeSelected" boolean NOT NULL,
    "UnsubscribeOutcome" character varying(32),
    CONSTRAINT "PK_cleanup_plan_items" PRIMARY KEY ("OwnerId", "PlanId", "ProviderMessageId"),
    CONSTRAINT "FK_cleanup_plan_items_cleanup_plans_OwnerId_PlanId" FOREIGN KEY ("OwnerId", "PlanId") REFERENCES mail.cleanup_plans ("OwnerId", "Id") ON DELETE CASCADE
);

CREATE TABLE mail.message_embeddings (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "ProviderMessageId" character varying(512) COLLATE "C" NOT NULL,
    "Model" character varying(256) NOT NULL,
    "Dimensions" integer NOT NULL,
    "ContentVersion" integer NOT NULL,
    "Vector" vector NOT NULL,
    CONSTRAINT "PK_message_embeddings" PRIMARY KEY ("OwnerId", "MailboxAlias", "ProviderMessageId"),
    CONSTRAINT "FK_message_embeddings_inbox_messages_OwnerId_MailboxAlias_Prov~" FOREIGN KEY ("OwnerId", "MailboxAlias", "ProviderMessageId") REFERENCES mail.inbox_messages ("OwnerId", "MailboxAlias", "ProviderMessageId") ON DELETE CASCADE
);

CREATE TABLE mail.inbox_keep_vectors (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "SenderKey" character varying(256) COLLATE "C" NOT NULL,
    "ProviderMessageId" character varying(512) COLLATE "C" NOT NULL,
    "Model" character varying(256) NOT NULL,
    "Dimensions" integer NOT NULL,
    "Vector" vector NOT NULL,
    "LearnedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_inbox_keep_vectors" PRIMARY KEY ("OwnerId", "MailboxAlias", "SenderKey", "ProviderMessageId"),
    CONSTRAINT "FK_inbox_keep_vectors_inbox_sender_preferences_OwnerId_Mailbox~" FOREIGN KEY ("OwnerId", "MailboxAlias", "SenderKey") REFERENCES mail.inbox_sender_preferences ("OwnerId", "MailboxAlias", "SenderKey") ON DELETE CASCADE
);

CREATE TABLE mail.message_action_items (
    "OwnerId" uuid NOT NULL,
    "ItemKey" character varying(64) COLLATE "C" NOT NULL,
    "ThreadKey" character varying(256) COLLATE "C" NOT NULL,
    "Action" text NOT NULL,
    "AskedOf" character varying(16) NOT NULL,
    "DueDate" date,
    "Ordinal" integer NOT NULL,
    CONSTRAINT "PK_message_action_items" PRIMARY KEY ("OwnerId", "ItemKey"),
    CONSTRAINT "FK_message_action_items_message_digest_threads_OwnerId_ThreadK~" FOREIGN KEY ("OwnerId", "ThreadKey") REFERENCES mail.message_digest_threads ("OwnerId", "ThreadKey") ON DELETE CASCADE
);

CREATE TABLE mail.folder_messages (
    "OwnerId" uuid NOT NULL,
    "MailboxAlias" character varying(64) NOT NULL,
    "FolderId" character varying(512) COLLATE "C" NOT NULL,
    "ProviderMessageId" character varying(512) COLLATE "C" NOT NULL,
    "Sender" character varying(256) NOT NULL,
    "SenderKey" character varying(256) COLLATE "C" NOT NULL,
    "Subject" character varying(512) NOT NULL,
    "Preview" text,
    "ReceivedAtUtc" timestamp with time zone NOT NULL,
    "IsRead" boolean NOT NULL,
    "ConversationId" character varying(512) COLLATE "C",
    "FirstSeenAtUtc" timestamp with time zone NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_folder_messages" PRIMARY KEY ("OwnerId", "MailboxAlias", "FolderId", "ProviderMessageId"),
    CONSTRAINT "FK_folder_messages_watched_folders_OwnerId_MailboxAlias_Folder~" FOREIGN KEY ("OwnerId", "MailboxAlias", "FolderId") REFERENCES mail.watched_folders ("OwnerId", "MailboxAlias", "FolderId") ON DELETE CASCADE
);

CREATE INDEX "IX_cleanup_instructions_OwnerId_MailboxAlias" ON mail.cleanup_instructions ("OwnerId", "MailboxAlias");

CREATE INDEX "IX_cleanup_plans_CreatedAtUtc" ON mail.cleanup_plans ("CreatedAtUtc");

CREATE UNIQUE INDEX "IX_cleanup_plans_OwnerId_ApplyJobId" ON mail.cleanup_plans ("OwnerId", "ApplyJobId") WHERE "ApplyJobId" IS NOT NULL;

CREATE INDEX "IX_cleanup_plans_OwnerId_MailboxAlias_CreatedAtUtc" ON mail.cleanup_plans ("OwnerId", "MailboxAlias", "CreatedAtUtc");

CREATE INDEX "IX_folder_messages_OwnerId_MailboxAlias_FolderId_ReceivedAtUtc" ON mail.folder_messages ("OwnerId", "MailboxAlias", "FolderId", "ReceivedAtUtc");

CREATE INDEX "IX_folder_messages_OwnerId_MailboxAlias_ProviderMessageId" ON mail.folder_messages ("OwnerId", "MailboxAlias", "ProviderMessageId");

CREATE INDEX "IX_inbox_messages_OwnerId_MailboxAlias_ConversationId" ON mail.inbox_messages ("OwnerId", "MailboxAlias", "ConversationId");

CREATE INDEX "IX_inbox_messages_OwnerId_ReceivedAtUtc" ON mail.inbox_messages ("OwnerId", "ReceivedAtUtc");

CREATE INDEX "IX_mailbox_selections_OwnerId_ConnectionAlias" ON mail.mailbox_selections ("OwnerId", "ConnectionAlias");

CREATE INDEX "IX_message_action_items_OwnerId_ThreadKey" ON mail.message_action_items ("OwnerId", "ThreadKey");

CREATE INDEX "IX_message_digest_threads_OwnerId_ConnectionAlias" ON mail.message_digest_threads ("OwnerId", "ConnectionAlias");

CREATE INDEX "IX_prepared_mailbox_operations_ExpiresAtUtc" ON mail.prepared_mailbox_operations ("ExpiresAtUtc");

CREATE INDEX "IX_prepared_mailbox_operations_OwnerId_ExpiresAtUtc" ON mail.prepared_mailbox_operations ("OwnerId", "ExpiresAtUtc");

CREATE INDEX "IX_prepared_mailbox_operations_OwnerId_MailboxAlias" ON mail.prepared_mailbox_operations ("OwnerId", "MailboxAlias");

CREATE INDEX "IX_message_embeddings_vector_1536_hnsw"
ON mail.message_embeddings USING hnsw (("Vector"::vector(1536)) vector_cosine_ops)
WHERE "Dimensions" = 1536;

INSERT INTO mail.__ef_migrations_mail ("MigrationId", "ProductVersion")
VALUES ('20261223013527_InitialCreate', '11.0.1');

COMMIT;
-- News
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('news.__ef_migrations_news') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'news') THEN
        CREATE SCHEMA news;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS news.__ef_migrations_news (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_news" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'news') THEN
        CREATE SCHEMA news;
    END IF;
END $EF$;

CREATE TABLE news.entries (
    "OwnerId" uuid NOT NULL,
    "SubscriptionId" uuid NOT NULL,
    "Key" character varying(64) NOT NULL,
    "ContentHash" character varying(64) NOT NULL,
    "FeedTitle" character varying(256) NOT NULL,
    "Title" character varying(256) NOT NULL,
    "Url" character varying(2048),
    "Excerpt" character varying(1024),
    "PublishedAtUtc" timestamp with time zone,
    "FirstSeenAtUtc" timestamp with time zone NOT NULL,
    "ArticleStatus" integer,
    "ArticleReason" character varying(256),
    "ArticleText" character varying(32768),
    "ArticleTitle" character varying(256),
    "ArticleAuthor" character varying(256),
    "ArticlePublishedAtUtc" timestamp with time zone,
    "ArticleRetryAtUtc" timestamp with time zone,
    "ArticleCredentialOrigin" character varying(2048) COLLATE "C",
    "FromPrivateFeed" boolean NOT NULL,
    CONSTRAINT "PK_entries" PRIMARY KEY ("OwnerId", "SubscriptionId", "Key"),
    CONSTRAINT "FK_entries_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE news.opml_lists (
    "OwnerId" uuid NOT NULL,
    "Id" uuid NOT NULL,
    "Url" character varying(2048) COLLATE "C" NOT NULL,
    "Title" character varying(256) NOT NULL,
    "LastSuccessfulSyncAtUtc" timestamp with time zone,
    "SyncError" character varying(256),
    CONSTRAINT "PK_opml_lists" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_opml_lists_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE news.preferences (
    "OwnerId" uuid NOT NULL,
    "Kind" integer NOT NULL,
    "Value" character varying(253) COLLATE "C" NOT NULL,
    "Weight" integer NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_preferences" PRIMARY KEY ("OwnerId", "Kind", "Value"),
    CONSTRAINT "FK_preferences_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE news.publishers (
    "OwnerId" uuid NOT NULL,
    "PublisherId" character varying(64) COLLATE "C" NOT NULL,
    "Name" character varying(128) NOT NULL,
    "Origin" character varying(2048) COLLATE "C" NOT NULL,
    "SignInUrl" character varying(2048) NOT NULL,
    "NavigationOrigins" text[] NOT NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_publishers" PRIMARY KEY ("OwnerId", "PublisherId"),
    CONSTRAINT "FK_publishers_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE news.subscriptions (
    "OwnerId" uuid NOT NULL,
    "Id" uuid NOT NULL,
    "FeedUrl" character varying(2048) COLLATE "C" NOT NULL,
    "Title" character varying(256) NOT NULL,
    "SiteUrl" character varying(2048),
    "Group" character varying(256),
    "IsPaused" boolean NOT NULL,
    "FeedSignInRequired" boolean NOT NULL,
    "CredentialRevision" uuid NOT NULL,
    "LastSuccessfulRefreshAtUtc" timestamp with time zone,
    "RefreshError" character varying(256),
    "RefreshErrorIsTransient" boolean NOT NULL,
    "LastRefreshExecutionId" uuid,
    "LastRefreshJobId" uuid,
    "LastRefreshChangedEntries" integer NOT NULL,
    "OpmlListId" uuid,
    "OpmlEntryUrl" character varying(2048) COLLATE "C",
    CONSTRAINT "PK_subscriptions" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_subscriptions_opml_lists_OwnerId_OpmlListId" FOREIGN KEY ("OwnerId", "OpmlListId") REFERENCES news.opml_lists ("OwnerId", "Id") ON DELETE CASCADE,
    CONSTRAINT "FK_subscriptions_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE news.credentials (
    "OwnerId" uuid NOT NULL,
    "SubscriptionId" uuid NOT NULL,
    "Use" integer NOT NULL,
    "Origin" character varying(2048) COLLATE "C" NOT NULL,
    "Status" integer NOT NULL,
    "ProtectedCredential" bytea,
    "AllowRemoteArticleText" boolean NOT NULL,
    CONSTRAINT "PK_credentials" PRIMARY KEY ("OwnerId", "SubscriptionId", "Use"),
    CONSTRAINT "FK_credentials_subscriptions_OwnerId_SubscriptionId" FOREIGN KEY ("OwnerId", "SubscriptionId") REFERENCES news.subscriptions ("OwnerId", "Id") ON DELETE CASCADE
);

CREATE INDEX "IX_entries_OwnerId_FirstSeenAtUtc" ON news.entries ("OwnerId", "FirstSeenAtUtc" DESC);

CREATE INDEX "IX_entries_OwnerId_FirstSeenAtUtc_SubscriptionId_Key" ON news.entries ("OwnerId", "FirstSeenAtUtc" DESC, "SubscriptionId", "Key") WHERE "ArticleText" IS NOT NULL;

CREATE INDEX "IX_entries_OwnerId_SubscriptionId_FirstSeenAtUtc_Key" ON news.entries ("OwnerId", "SubscriptionId", "FirstSeenAtUtc", "Key") WHERE "ArticleStatus" IS NULL OR "ArticleRetryAtUtc" IS NOT NULL;

CREATE UNIQUE INDEX "IX_opml_lists_OwnerId_Url" ON news.opml_lists ("OwnerId", "Url");

CREATE UNIQUE INDEX "IX_publishers_OwnerId_Origin" ON news.publishers ("OwnerId", "Origin");

CREATE UNIQUE INDEX "IX_subscriptions_OwnerId_FeedUrl" ON news.subscriptions ("OwnerId", "FeedUrl");

CREATE INDEX "IX_subscriptions_OwnerId_OpmlListId" ON news.subscriptions ("OwnerId", "OpmlListId");

INSERT INTO news.__ef_migrations_news ("MigrationId", "ProductVersion")
VALUES ('20261223013530_InitialCreate', '11.0.1');

COMMIT;
-- News.Rss
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('rss.__ef_migrations_rss') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'rss') THEN
        CREATE SCHEMA rss;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS rss.__ef_migrations_rss (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_rss" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'rss') THEN
        CREATE SCHEMA rss;
    END IF;
END $EF$;

CREATE TABLE rss.rss_feed_state (
    "Id" uuid NOT NULL,
    "OwnerId" uuid NOT NULL,
    "SubscriptionId" uuid,
    "OpmlListId" uuid,
    "ETag" text,
    "LastModified" timestamp with time zone,
    "ValidatorUrl" character varying(2048) NOT NULL,
    "DocumentHash" character varying(64) NOT NULL,
    "CredentialRevision" uuid NOT NULL,
    CONSTRAINT "PK_rss_feed_state" PRIMARY KEY ("Id"),
    CONSTRAINT ck_rss_feed_state_one_source CHECK (("SubscriptionId" IS NULL) <> ("OpmlListId" IS NULL)),
    CONSTRAINT "FK_rss_feed_state_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_rss_feed_state_OwnerId_OpmlListId" ON rss.rss_feed_state ("OwnerId", "OpmlListId");

CREATE UNIQUE INDEX "IX_rss_feed_state_OwnerId_SubscriptionId" ON rss.rss_feed_state ("OwnerId", "SubscriptionId");

INSERT INTO rss.__ef_migrations_rss ("MigrationId", "ProductVersion")
VALUES ('20261223013532_InitialCreate', '11.0.1');

COMMIT;
-- Today
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('today.__ef_migrations_today') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'today') THEN
        CREATE SCHEMA today;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS today.__ef_migrations_today (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_today" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'today') THEN
        CREATE SCHEMA today;
    END IF;
END $EF$;

CREATE TABLE today.paper_schedules (
    "OwnerId" uuid NOT NULL,
    "Enabled" boolean NOT NULL,
    "LocalTime" time without time zone NOT NULL,
    "TimeZoneId" character varying(64) NOT NULL,
    "NextDueUtc" timestamp with time zone,
    "LastEditionDate" date,
    "UpdatedAtUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_paper_schedules" PRIMARY KEY ("OwnerId"),
    CONSTRAINT "FK_paper_schedules_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_paper_schedules_Enabled_NextDueUtc" ON today.paper_schedules ("Enabled", "NextDueUtc");

INSERT INTO today.__ef_migrations_today ("MigrationId", "ProductVersion")
VALUES ('20261223013534_InitialCreate', '11.0.1');

COMMIT;
-- Weather
DO $EFHistory$
BEGIN
    IF pg_catalog.to_regclass('weather.__ef_migrations_weather') IS NULL THEN
        BEGIN
            DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'weather') THEN
        CREATE SCHEMA weather;
    END IF;
END $EF$;
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
        BEGIN
            CREATE TABLE IF NOT EXISTS weather.__ef_migrations_weather (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_weather" PRIMARY KEY ("MigrationId")
);
        EXCEPTION WHEN duplicate_schema OR duplicate_table OR duplicate_object OR unique_violation THEN
            NULL;
        END;
        PERFORM 1 FROM pg_catalog.pg_class LIMIT 1;
    END IF;
END $EFHistory$;

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'weather') THEN
        CREATE SCHEMA weather;
    END IF;
END $EF$;

CREATE TABLE weather.places (
    "OwnerId" uuid NOT NULL,
    "Id" bigint NOT NULL,
    "City" character varying(200) NOT NULL,
    "Region" character varying(200),
    "Country" character varying(200),
    "Latitude" double precision NOT NULL,
    "Longitude" double precision NOT NULL,
    "Label" character varying(80),
    "IsDefault" boolean NOT NULL,
    CONSTRAINT "PK_places" PRIMARY KEY ("OwnerId", "Id"),
    CONSTRAINT "FK_places_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE TABLE weather.preferences (
    "OwnerId" uuid NOT NULL,
    "Unit" integer NOT NULL,
    CONSTRAINT "PK_preferences" PRIMARY KEY ("OwnerId"),
    CONSTRAINT "FK_preferences_owners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES owners ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_places_OwnerId" ON weather.places ("OwnerId") WHERE "IsDefault";

INSERT INTO weather.__ef_migrations_weather ("MigrationId", "ProductVersion")
VALUES ('20261223013536_InitialCreate', '11.0.1');

COMMIT;

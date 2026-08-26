import { joinSession } from "@github/copilot-sdk/extension";
import { createMailboxSession } from "./mailbox-core.mjs";

const mailbox = createMailboxSession();

const session = await joinSession({
  commands: [
    {
      name: "mailbox",
      description: "Register, list, remove, and select personal Microsoft mailboxes for Graph tools.",
      handler: async (ctx) => {
        const [subcommand = "status", ...rest] = splitArgs(ctx.args ?? "");
        try {
          if (subcommand === "add" || subcommand === "register") {
            const alias = rest[0];
            const device = await mailbox.registerWithDeviceCode({ alias });
            await session.log(device.message || `Open ${device.verification_uri} and enter code ${device.user_code}.`, { level: "info" });
            const account = await device.complete();
            await session.log(`Registered and selected ${describeAccount(account)}.`, { level: "info" });
            return;
          }
          if (subcommand === "select") {
            const selector = rest[0];
            if (!selector) throw new Error("Usage: /mailbox select <account-id-or-alias>");
            const account = await mailbox.selectAccount(selector);
            await session.log(`Selected ${describeAccount(account)} for this session.`, { level: "info" });
            return;
          }
          if (subcommand === "list") {
            const accounts = await mailbox.listAccounts();
            await session.log(accounts.length ? accounts.map(describeAccount).join("\n") : "No personal mailboxes are registered.", { level: "info" });
            return;
          }
          if (subcommand === "remove" || subcommand === "logout") {
            const selector = rest[0];
            if (!selector) throw new Error("Usage: /mailbox remove <account-id-or-alias>");
            const account = await mailbox.removeAccount(selector);
            await session.log(`Removed ${describeAccount(account)}.`, { level: "info" });
            return;
          }
          if (subcommand === "status") {
            const selected = mailbox.getSelectedAccountId();
            await session.log(selected ? `Selected mailbox accountId: ${selected}` : "No mailbox selected. Run /mailbox select <account-id-or-alias>.", { level: "info" });
            return;
          }
          throw new Error("Usage: /mailbox [add|register|select|list|remove|logout|status]");
        } catch (error) {
          await session.log(error.message, { level: "error" });
        }
      },
    },
    {
      name: "mail",
      description: "Confirm prepared personal mailbox batch operations with /mail confirm <confirmation-id>.",
      handler: async (ctx) => {
        const [subcommand, confirmationId] = splitArgs(ctx.args ?? "");
        try {
          if (subcommand !== "confirm" || !confirmationId) {
            throw new Error("Usage: /mail confirm <confirmation-id>");
          }
          const pending = mailbox.confirmBatch(confirmationId);
          await session.log(`Confirmed mailbox batch ${pending.confirmationId}. Copilot may now call mailbox_execute_confirmed_batch.`, { level: "info" });
        } catch (error) {
          await session.log(error.message, { level: "error" });
        }
      },
    },
  ],
  tools: [
    {
      name: "mailbox_list_accounts",
      description: "List personal Microsoft mailbox accounts registered for this project extension. Select one with /mailbox select before using mailbox tools.",
      parameters: { type: "object", properties: {}, additionalProperties: false },
      handler: () => mailbox.listAccounts(),
    },
    {
      name: "mailbox_list_folders",
      description: "List mail folders for the explicitly selected personal mailbox accountId.",
      parameters: {
        type: "object",
        required: ["accountId"],
        properties: {
          accountId: { type: "string" },
          parentFolderId: { type: "string" },
          includeChildren: { type: "boolean", default: true },
        },
        additionalProperties: false,
      },
      handler: (args) => mailbox.listFolders(args),
    },
    {
      name: "mailbox_create_folder",
      description: "Create a mail folder in the explicitly selected personal mailbox accountId. Use before preparing moves only when the user asked for the folder.",
      parameters: {
        type: "object",
        required: ["accountId", "displayName"],
        properties: {
          accountId: { type: "string" },
          displayName: { type: "string" },
          parentFolderId: { type: "string" },
        },
        additionalProperties: false,
      },
      handler: (args) => mailbox.createFolder(args),
    },
    {
      name: "mailbox_list_messages",
      description: "Read a page of messages from a folder in the explicitly selected personal mailbox. Returns a signed account-bound cursor when more messages are available.",
      parameters: {
        type: "object",
        required: ["accountId"],
        properties: {
          accountId: { type: "string" },
          folderId: { type: "string", default: "inbox" },
          top: { type: "integer", minimum: 1, maximum: 50, default: 20 },
          cursor: { type: "string" },
        },
        additionalProperties: false,
      },
      handler: (args) => mailbox.listMessages(args),
    },
    {
      name: "mailbox_search_messages",
      description: "Search messages in the explicitly selected personal mailbox. Returns a signed account-bound cursor when more results are available.",
      parameters: {
        type: "object",
        required: ["accountId", "query"],
        properties: {
          accountId: { type: "string" },
          query: { type: "string" },
          top: { type: "integer", minimum: 1, maximum: 50, default: 20 },
          cursor: { type: "string" },
        },
        additionalProperties: false,
      },
      handler: (args) => mailbox.searchMessages(args),
    },
    {
      name: "mailbox_get_message",
      description: "Read one message from the explicitly selected personal mailbox by exact message id.",
      parameters: {
        type: "object",
        required: ["accountId", "messageId"],
        properties: { accountId: { type: "string" }, messageId: { type: "string" } },
        additionalProperties: false,
      },
      handler: (args) => mailbox.getMessage(args),
    },
    {
      name: "mailbox_update_message_state",
      description: "Update non-destructive message state such as read/unread or categories in the explicitly selected personal mailbox.",
      parameters: {
        type: "object",
        required: ["accountId", "messageId"],
        properties: {
          accountId: { type: "string" },
          messageId: { type: "string" },
          isRead: { type: "boolean" },
          categories: { type: "array", items: { type: "string" } },
        },
        additionalProperties: false,
      },
      handler: (args) => mailbox.updateMessageState(args),
    },
    {
      name: "mailbox_prepare_batch_operation",
      description: "Prepare a destructive personal mailbox batch of move/delete operations. This does not write to Graph; user must approve with /mail confirm <confirmation-id> before execution.",
      parameters: {
        type: "object",
        required: ["accountId", "operations"],
        properties: {
          accountId: { type: "string" },
          operations: {
            type: "array",
            minItems: 1,
            items: {
              type: "object",
              required: ["kind", "messageId"],
              properties: {
                kind: { type: "string", enum: ["move", "delete"] },
                messageId: { type: "string" },
                destinationFolderId: { type: "string" },
                clientReference: { type: "string" },
              },
              additionalProperties: false,
            },
          },
        },
        additionalProperties: false,
      },
      handler: (args) => {
        const pending = mailbox.prepareBatch(args);
        return {
          confirmationId: pending.confirmationId,
          accountId: pending.accountId,
          operations: pending.operations,
          requiredApproval: `/mail confirm ${pending.confirmationId}`,
        };
      },
    },
    {
      name: "mailbox_execute_confirmed_batch",
      description: "Execute a previously prepared and /mail-confirmed personal mailbox move/delete batch sequentially, retaining per-item success, failure, and unknown outcomes.",
      parameters: {
        type: "object",
        required: ["accountId", "confirmationId"],
        properties: { accountId: { type: "string" }, confirmationId: { type: "string" } },
        additionalProperties: false,
      },
      handler: (args) => mailbox.executeBatch(args),
    },
  ],
});

function splitArgs(text) {
  return text.match(/(?:[^\s"]+|"[^"]*")+/g)?.map((part) => part.replace(/^"|"$/g, "")) ?? [];
}

function describeAccount(account) {
  const label = account.alias ? `${account.alias} ` : "";
  const email = account.email ? `<${account.email}> ` : "";
  return `${label}${email}(${account.id})`;
}

import { createMailboxAccounts } from "./calendar-utilities/accounts.mjs";
import { openStore } from "./calendar-utilities/store.mjs";

/** @type {ReturnType<typeof openStore> | undefined} */
let store;
/** @type {ReturnType<typeof createMailboxAccounts> | undefined} */
let accounts;

export function getStore() {
    return store ??= openStore();
}

export function getMailboxAccounts() {
    return accounts ??= createMailboxAccounts(getStore());
}

export async function listConnectedMailboxes() {
    return getMailboxAccounts().list();
}

/** @param {{id: string, alias: string}} account */
export async function getAccessToken(account) {
    if (account.alias !== account.id) throw new Error("The mailbox selection is no longer valid. Select an account connected in Taylor OS.");
    return getMailboxAccounts().getAccessToken(account);
}

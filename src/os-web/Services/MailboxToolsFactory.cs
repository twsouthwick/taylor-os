namespace TayOs.Services;

/// <summary>
/// Creates a <see cref="MailboxTools"/> instance bound to one mailbox alias. Registered as the
/// singleton in DI (it holds no per-mailbox state itself); callers - Razor components, agents,
/// anything that needs to act on a specific mailbox - ask it for a <see cref="MailboxTools"/>
/// parameterized with that mailbox, rather than relying on an ambient "currently selected
/// mailbox" global.
/// </summary>
public sealed class MailboxToolsFactory
{
    private readonly MailboxAuthService _authService;
    private readonly MailboxOperationService _operationService;

    public MailboxToolsFactory(MailboxAuthService authService, MailboxOperationService operationService)
    {
        _authService = authService;
        _operationService = operationService;
    }

    public MailboxTools Create(Guid ownerId, string mailboxAlias) =>
        new(_authService, _operationService, ownerId, mailboxAlias);
}

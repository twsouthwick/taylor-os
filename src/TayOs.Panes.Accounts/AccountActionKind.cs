namespace TayOs.Components.Panes.Accounts;

/// <summary>How prominent an account action is.</summary>
public enum AccountActionKind
{
    Secondary,
    Primary,

    /// <summary>Removes something; set apart so it isn't mistaken for the primary action.</summary>
    Danger,
}
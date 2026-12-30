namespace TayOs.Components.Panes;

/// <summary>The Git revision the host was built from, shown in Settings.</summary>
public sealed record DeploymentRevision(string? Value)
{
    /// <summary>The full commit SHA, or null when the build recorded none or an invalid one.</summary>
    public string? Commit => Value is { Length: 40 or 64 } value && value.All(char.IsAsciiHexDigit) ? value : null;
}

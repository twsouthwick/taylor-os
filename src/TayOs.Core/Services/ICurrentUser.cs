using TayOs.Models;

namespace TayOs.Services;

public interface ICurrentUser
{
    /// <summary>Gets the owner, or throws <see cref="UnauthorizedAccessException"/> outside a valid user scope.</summary>
    TayOsUser User { get; }
}

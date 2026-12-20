using TayOs.Google;
using TayOs.Providers.Microsoft;

namespace TayOs.Services;

internal static class AccountProviderKinds
{
    public static readonly IReadOnlyList<AccountProviderKind> All = [GraphAccountProvider.ProviderKind, GoogleAccountProvider.ProviderKind];

    public static AccountProviderKind? Find(string? id) => All.SingleOrDefault(kind => kind.Id == id);
}

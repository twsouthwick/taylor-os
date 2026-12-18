using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes.Messages;

internal static class MessagesPaneInputs
{
    internal static IServiceCollection AddMessagesPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton<IMessagesPaneSource, MessagesPaneSource>();
        services.TryAddSingleton<IMessageDigestStore, MessageDigestStore>();
        services.TryAddSingleton<IMessagesPaneDigest, MessagesPaneDigest>();
        return services;
    }

    private sealed class MessagesPaneSource(IMessageThreadSource threads) : IMessagesPaneSource
    {
        public TimeSpan ActiveWithin => MessageThreadLimits.DefaultActiveWithin;

        public async Task<PaneMessages> ListRecentAsync(Guid ownerId, CancellationToken ct)
        {
            var list = await threads.ListRecentThreadsAsync(ownerId, new MessageThreadQuery(ActiveWithin), ct);
            var connections = list.Connections.Select(connection => new PaneMessageConnection(connection.Alias,
                connection.DisplayName, connection.Source, connection.State, connection.LastSyncedAtUtc)).ToArray();
            // Only counts leave this adapter; message previews stay out of the pane.
            return new PaneMessages(connections, list.Threads.Select(ToPane).ToArray());
        }

        public async Task<IReadOnlyList<PaneMessageThread>> ReadThreadsAsync(Guid ownerId, IReadOnlyCollection<string> keys,
            CancellationToken ct)
        {
            if (keys.Count == 0)
            {
                return [];
            }

            // One read of the longest window finds digest threads that have dropped out of the recent list.
            var wanted = keys.ToHashSet(StringComparer.Ordinal);
            var list = await threads.ListRecentThreadsAsync(ownerId,
                new MessageThreadQuery(MessageThreadLimits.MaxActiveWithin, MaxThreads: null), ct);
            return list.Threads.Where(thread => wanted.Contains(thread.Key)).Select(ToPane).ToArray();
        }

        private static PaneMessageThread ToPane(MessageThread thread) => new(thread.Key, thread.Connection.Alias,
            thread.Connection.Source, thread.Subject, thread.Participants.Count, thread.Messages.Count,
            thread.LatestActivity, thread.NeedsYou);
    }

    private sealed class MessagesPaneDigest(IMessageDigestStore store, TimeProvider clock) : IMessagesPaneDigest
    {
        public async Task<PaneMessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct)
        {
            if (await store.ReadAsync(ownerId, ct) is not { } digest)
            {
                return null;
            }

            IReadOnlyDictionary<string, ActionItemState> states = digest.ActionItems.Count == 0
                ? new Dictionary<string, ActionItemState>() : await store.ReadActionItemStatesAsync(ownerId, ct);
            var threads = digest.Threads.ToDictionary(thread => thread.Key, StringComparer.Ordinal);
            return new PaneMessageDigest(digest.GeneratedAtUtc, digest.Topics.Select(topic => new PaneDigestTopic(topic.Title,
                topic.ThreadKeys.Select(key => threads[key]).Select(thread => new PaneDigestThread(thread.Key, thread.Subject,
                    thread.Summary, thread.NeedsYou, thread.LatestActivityUtc)).ToArray())).ToArray(), digest.OmittedThreads)
            {
                ActionItems = digest.ActionItems.Where(item => threads.ContainsKey(item.ThreadKey)).Select(item =>
                {
                    var thread = threads[item.ThreadKey];
                    return new PaneActionItem(item.Key, item.ThreadKey, thread.Subject, item.Action, item.AskedOf switch
                    {
                        ActionItemAssignee.Me => PaneActionAssignee.Me,
                        ActionItemAssignee.Other => PaneActionAssignee.Other,
                        _ => PaneActionAssignee.Unknown
                    }, item.Due, thread.LatestActivityUtc, states.GetValueOrDefault(item.Key) switch
                    {
                        ActionItemState.Done => PaneActionItemState.Done,
                        ActionItemState.Dismissed => PaneActionItemState.Dismissed,
                        _ => PaneActionItemState.Open
                    });
                }).ToArray()
            };
        }

        public Task<bool> SetActionItemStateAsync(Guid ownerId, string itemKey, PaneActionItemState state, CancellationToken ct) =>
            store.SetActionItemStateAsync(ownerId, itemKey, state switch
            {
                PaneActionItemState.Open => ActionItemState.Open,
                PaneActionItemState.Done => ActionItemState.Done,
                PaneActionItemState.Dismissed => ActionItemState.Dismissed,
                _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown action item state.")
            }, clock.GetUtcNow(), ct);
    }
}

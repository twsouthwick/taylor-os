using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes.Messages;

internal static class MessagesPaneInputs
{
    internal static IServiceCollection AddMessagesPaneInputs(this IServiceCollection services)
    {
        if (!services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(IMessageThreadSource)))
            return services;
        return services.AddPaneView<MessagesPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            MessagesPaneSource.Attach(context.Host, context.Services);
        }
    }

    private sealed class MessagesPaneSource(IMessageThreadSource threads) : IMessagesPaneSource
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserMail>() is { } mail)
            {
                user.Features.Set<IMessagesPaneSource>(new MessagesPaneSource(mail.Threads));
                user.Features.Set<IMessagesPaneDigest>(new MessagesPaneDigest(mail.Digests, services.GetRequiredService<TimeProvider>()));
            }
        }

        public TimeSpan ActiveWithin => MessageThreadLimits.DefaultActiveWithin;

        public async Task<PaneMessages> ListRecentAsync(CancellationToken ct)
        {
            var list = await threads.ListRecentThreadsAsync(new MessageThreadQuery(ActiveWithin), ct);
            var connections = list.Connections.Select(ToPane).ToArray();
            // Only counts leave this adapter for lists; message text is read one conversation at a time.
            return new PaneMessages(connections, list.Threads.Select(ToPane).ToArray());
        }

        public async Task<IReadOnlyList<PaneMessageThread>> ReadThreadsAsync(IReadOnlyCollection<string> keys,
            CancellationToken ct)
        {
            if (keys.Count == 0)
            {
                return [];
            }

            // One read of the longest window finds digest threads that have dropped out of the recent list.
            var wanted = keys.ToHashSet(StringComparer.Ordinal);
            var list = await threads.ListRecentThreadsAsync(new MessageThreadQuery(MessageThreadLimits.MaxActiveWithin, MaxThreads: null), ct);
            return list.Threads.Where(thread => wanted.Contains(thread.Key)).Select(ToPane).ToArray();
        }

        public async Task<PaneThreadDetail?> ReadThreadAsync(string key, CancellationToken ct) =>
            await threads.ReadThreadAsync(key, ct) is { } thread
                ? new(ToPane(thread), ToPane(thread.Connection), thread.Messages.Select(message => new PaneThreadMessage(message.Sender, message.SentAt, message.IsFromOwner,
                    message.Text, message.BodyState switch
                    {
                        ThreadMessageBodyState.Saved => PaneMessageBodyState.Saved,
                        ThreadMessageBodyState.Failed => PaneMessageBodyState.Failed,
                        ThreadMessageBodyState.Pending => PaneMessageBodyState.Pending,
                        _ => PaneMessageBodyState.Unavailable
                    }, message.BodyState == ThreadMessageBodyState.Saved ? message.Body ?? "" : null, message.BodyTruncated)).ToArray())
                : null;

        private static PaneMessageConnection ToPane(MessageConnection connection) => new(connection.Alias,
            connection.DisplayName, connection.Source, connection.State, connection.LastSyncedAtUtc);

        private static PaneMessageThread ToPane(MessageThread thread) => new(thread.Key, thread.Connection.Alias,
            thread.Connection.Source, thread.Subject, thread.Participants.Count, thread.Messages.Count,
            thread.LatestActivity, thread.NeedsYou);
    }

    private sealed class MessagesPaneDigest(IMessageDigests store, TimeProvider clock) : IMessagesPaneDigest
    {
        public async Task<PaneMessageDigest?> ReadAsync(CancellationToken ct)
        {
            if (await store.ReadAsync(ct) is not { } digest)
            {
                return null;
            }

            IReadOnlyDictionary<string, ActionItemState> states = digest.ActionItems.Count == 0
                ? new Dictionary<string, ActionItemState>() : await store.ReadActionItemStatesAsync(ct);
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

        public Task<bool> SetActionItemStateAsync(string itemKey, PaneActionItemState state, CancellationToken ct) =>
            store.SetActionItemStateAsync(itemKey, state switch
            {
                PaneActionItemState.Open => ActionItemState.Open,
                PaneActionItemState.Done => ActionItemState.Done,
                PaneActionItemState.Dismissed => ActionItemState.Dismissed,
                _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown action item state.")
            }, clock.GetUtcNow(), ct);
    }
}

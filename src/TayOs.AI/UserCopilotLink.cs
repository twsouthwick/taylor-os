namespace TayOs.Ai;

/// <summary>
/// The AI module's owner link: creates the user's Copilot session store and Copilot chat client, and registers the chat
/// client with the user's host so it closes with the user. Read them with <c>user.CopilotSessions</c> and the user's
/// <see cref="IChatClient"/> feature.
/// </summary>
internal sealed class UserCopilotLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var store = ActivatorUtilities.CreateInstance<CopilotSessionStore>(context.Services, user);
        user.Features.Set<ICopilotSessionStore>(store);
        user.Features.Set<ICopilotSessionReader>(store);

        var chat = ActivatorUtilities.CreateInstance<CopilotChatClient>(context.Services, user);
        context.RegisterForDispose(chat.Lifetime);
        user.Features.Set<IChatClient>(chat);
        if (context.Services.GetService<IEmbeddingGenerator<string, Embedding<float>>>() is { } embeddings)
            user.Features.Set<IEmbeddingGenerator<string, Embedding<float>>>(new UserEmbeddingGenerator(user, embeddings));
        return next();
    }
}

internal static class UserCopilotExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's Copilot session journal, including the writes job attempts record.</summary>
        internal ICopilotSessionStore CopilotSessionStore => user.Features.Get<ICopilotSessionStore>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with Copilot sessions.");
    }
}

internal static class UserCopilotRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds the AI owner link to the user chain, with the shared registrations that forward to the scope's user for
        /// consumers that still take the chat client or session reader from DI.
        /// </summary>
        internal ITayOsBuilder AddUserCopilot()
        {
            tayOs.Builder.Services.AddCopilotChatClient().AddCopilotSessionReader();
            return tayOs.AddIntegrationProvider(CopilotChatClient.Provider)
                .AddIntegrationProvider(UserEmbeddingGenerator.Provider)
                .AddFeatureProvider<IUserFeatureContext, UserCopilotLink>();
        }
    }
}

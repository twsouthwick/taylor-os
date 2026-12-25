namespace TayOs.Ai;

public static class AiRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers model access behind <c>Microsoft.Extensions.AI</c>: each user's Copilot client as its
        /// <see cref="IChatClient"/>, the configured endpoint as the owner-agnostic
        /// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> (none when it isn't configured), and each user's Copilot
        /// session journal with its tables, lifecycle and retention. Agent factories
        /// registered earlier, such as test fakes, take precedence.
        /// </summary>
        public ITayOsBuilder AddAI()
        {
            var services = tayOs.Builder.Services;
            if (services.Any(descriptor => descriptor.ServiceType == typeof(AiMarker)))
            {
                return tayOs;
            }

            services.AddSingleton<AiMarker>();
            services.AddTayOsCopilot().AddTayOsAiProviders().AddTayOsCopilotSessions();
            services.AddTayOsEmbeddings(tayOs.Builder.Configuration);
            services.TryAddScoped<CopilotSessionLifecycle>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAttemptObserver, CopilotSessionLifecycle>(
                provider => provider.GetRequiredService<CopilotSessionLifecycle>()));
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountRemovalObserver, CopilotSessionLifecycle>(
                provider => provider.GetRequiredService<CopilotSessionLifecycle>()));
            tayOs.AddUserCopilot();
            tayOs.AddUserPresence<OwnerCopilotSessions, OwnerCopilotSessionsLink>();
            return tayOs.AddDbModelPlugin<CopilotSessionModel>().AddRetentionPolicy<CopilotSessionRetention>();
        }
    }

    private sealed class AiMarker;
}

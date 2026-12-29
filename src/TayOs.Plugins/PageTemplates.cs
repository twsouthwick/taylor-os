using Microsoft.Extensions.DependencyInjection;
using TayOs.Pages;

namespace TayOs.Plugins;

public static class PageTemplateExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers a page template that owners can start a page from. A starter template is also copied into each owner's
        /// pages on first use. Registering the same template again has no effect; reusing its ID for another one throws.
        /// </summary>
        public ITayOsBuilder AddPageTemplate(PageTemplate template)
        {
            ArgumentNullException.ThrowIfNull(template);
            template.Validate();
            var existing = builder.Builder.Services
                .Select(service => service.IsKeyedService ? null : service.ImplementationInstance as PageTemplate)
                .FirstOrDefault(registered => registered?.Id == template.Id);
            if (existing is not null)
                return existing == template
                    ? builder
                    : throw new InvalidOperationException($"A different page template already uses the ID '{template.Id}'.");
            builder.Builder.Services.AddSingleton(template);
            return builder;
        }
    }
}

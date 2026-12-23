using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Mail;

namespace TayOs.Tests.Infrastructure;

/// <summary>The Mail module's HTML-to-text conversion, resolved through its public entry point.</summary>
internal static class MailHtml
{
    internal static IHtmlToText Converter { get; } = Create();

    private static IHtmlToText Create()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddMail();
        return builder.Services.BuildServiceProvider().GetRequiredService<IHtmlToText>();
    }
}

using TayOs.Components;
using TayOs.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddSingleton<ICopilotTaskRunner, DemoCopilotTaskRunner>();
builder.Services.AddSingleton<IAgentOrchestratorService, InMemoryAgentOrchestratorService>();
builder.Services.AddSingleton<MailboxSelectionStore>();
builder.Services.AddSingleton(sp => sp.GetRequiredService<MailboxSelectionStore>().Load());
builder.Services.AddSingleton<MailboxAuthService>();
builder.Services.AddSingleton<MailboxOperationService>();
builder.Services.AddSingleton<MailboxTools>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

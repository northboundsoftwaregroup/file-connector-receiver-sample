using FileConnector.ReceiverSample;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ReceiverOptions>(builder.Configuration.GetSection("Receiver"));
builder.Services.AddSingleton<IngestStore>();

// Reject bodies larger than File Connector ever sends before reading them.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = DeliveryRules.MaxBytes);

// Loopback only unless you configure Urls yourself (for example behind an HTTPS reverse proxy).
if (string.IsNullOrEmpty(builder.Configuration["Urls"]))
{
    builder.WebHost.UseUrls("http://127.0.0.1:5080");
}

var app = builder.Build();

app.Services.GetRequiredService<IngestStore>().Initialize();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapPost("/connector/deliver", DeliveryEndpoint.HandleAsync);

if (app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReceiverOptions>>().Value.EnableStats)
{
    app.MapGet("/stats", (IngestStore store) =>
    {
        var (deliveries, pending) = store.TotalCounts();
        return Results.Ok(new { deliveries, pendingJobs = pending });
    });
}

app.Run();

/// <summary>Exposed for WebApplicationFactory in the tests.</summary>
public partial class Program { }

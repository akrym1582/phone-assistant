using PhoneAssistant.Services;

var builder = WebApplication.CreateBuilder(args);
var key = RelayProtocol.Key(builder.Configuration["Phone:OperatorRelayKey"] ?? string.Empty);
var node = builder.Configuration.GetValue<int>("Phone:OperatorRelayNode");
var app = builder.Build();
var relay = new RelayHub();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(2),
    KeepAliveTimeout = TimeSpan.FromSeconds(2),
});
app.MapGet("/healthz", () => Results.Ok());
app.MapGet("/relay", (HttpContext context) => Serve(context, false));
app.MapGet("/control", (HttpContext context) => Serve(context, true));
await app.RunAsync();

async Task Serve(HttpContext context, bool control)
{
    if (!context.Request.IsHttps || !context.WebSockets.IsWebSocketRequest ||
        context.Request.Headers.ContainsKey("Origin") || context.Request.QueryString.HasValue ||
        RelayProtocol.Verify(key, node, context.Request.Headers.Authorization.ToString(), control) is not { } grant ||
        !relay.Consume(grant))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping, context.RequestAborted);
    try
    {
        if (control)
        {
            await relay.Notify(socket, stop.Token);
        }
        else
        {
            await relay.Join(socket, grant, stop.Token);
        }
    }
    catch (Exception error) when (error is System.Net.WebSockets.WebSocketException or OperationCanceledException or IOException)
    {
        app.Logger.LogDebug("Relay peer disconnected {Error}", error.GetType().Name);
    }
    finally
    {
        socket.Abort();
    }
}

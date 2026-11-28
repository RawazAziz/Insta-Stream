using InstaStream.Engine.Graphics;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using InstaStream.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();

var app = builder.Build();

// Standalone web API uses a real playback engine instance and explicit API key configuration
var requiredApiKey = builder.Configuration["Playout:ApiKey"] ?? PlayoutRemoteHost.GetOrCreateProtectedApiKey();
using var outputDevice = new SimulatedOutputDevice();
using var cgEngine = new SkiaCGOverlayEngine();
using var playbackEngine = new FFmpegPlaybackEngine(outputDevice, cgEngine: cgEngine);
var bridge = new EnginePlayoutRemoteBridge(playbackEngine, null, cgEngine);

PlayoutRemoteHost.MapPlayoutEndpoints(app, bridge, requiredApiKey);

app.Run();

public partial class Program { }

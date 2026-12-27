using Microsoft.Extensions.DependencyInjection;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;
using InstaStream.Engine.Output;
using InstaStream.Engine.Graphics;
using InstaStream.Engine.Logging;
using InstaStream.Engine.Scheduling;
using InstaStream.Engine.Services;

namespace InstaStream.Engine;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddInstaStreamEngine(this IServiceCollection services)
    {
        services.AddSingleton<IMediaDecoderFactory, MediaDecoderFactory>();
        services.AddSingleton<IPlaybackEngine, FFmpegPlaybackEngine>();
        services.AddSingleton<IOutputDevice, SimulatedOutputDevice>();
        services.AddSingleton<IAudioOutput, NAudioOutput>();
        services.AddSingleton<INdiOutputService, NdiOutputService>();
        services.AddSingleton<IDeckLinkOutputService, DeckLinkOutputService>();
        services.AddSingleton<SkiaCGOverlayEngine>();
        services.AddSingleton<ICGEngine>(sp => sp.GetRequiredService<SkiaCGOverlayEngine>());
        services.AddSingleton<IPlayLogger, PlayLoggerService>();
        services.AddSingleton<BroadcastSchedulerService>();
        services.AddSingleton<IScheduler>(sp => sp.GetRequiredService<BroadcastSchedulerService>());
        services.AddSingleton<HotkeyService>();
        services.AddSingleton<IHotkeyService>(sp => sp.GetRequiredService<HotkeyService>());
        services.AddSingleton<MediaScannerService>();
        services.AddSingleton<IMediaScanner>(sp => sp.GetRequiredService<MediaScannerService>());
        services.AddSingleton<WatchFolderService>();
        services.AddSingleton<CrashRecoveryService>();
        services.AddSingleton<TickerDataFeedService>();
        services.AddSingleton<BroadcastOptimizerService>();

        return services;
    }
}

public class SilentAudioOutput : IAudioOutput
{
    public double Volume { get; set; } = 1.0;
    public bool IsMuted { get; set; } = false;

    public Task<bool> InitializeAsync(int sampleRate, int channels) => Task.FromResult(true);
    public Task StartAsync() => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
    public Task WriteAsync(IAudioFrame frame) => Task.CompletedTask;
    public void Dispose() { }
}
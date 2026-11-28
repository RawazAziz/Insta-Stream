using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using InstaStream.Core.Interfaces;
using InstaStream.Data.EntityFramework;
using InstaStream.Data.Repositories;

namespace InstaStream.Data;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddInstaStreamData(this IServiceCollection services, string? connectionString = null)
    {
        services.AddDbContext<InstaStreamDbContext>((sp, options) =>
        {
            if (!string.IsNullOrEmpty(connectionString))
            {
                options.UseSqlite(connectionString);
            }
            else
            {
                var dbPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "InstaStream",
                    "instream.db");
                Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
                options.UseSqlite($"Data Source={dbPath}")
                       .AddInterceptors(SqliteBusyTimeoutInterceptor.Instance);
            }
        });

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IMediaItemRepository, MediaItemRepository>();
        services.AddScoped<IPlaylistRepository, PlaylistRepository>();
        services.AddScoped<IPlaylistItemRepository, PlaylistItemRepository>();
        services.AddScoped<ICGTemplateRepository, CGTemplateRepository>();
        services.AddScoped<IScheduleRepository, ScheduleRepository>();
        services.AddScoped<IAdBreakRepository, AdBreakRepository>();
        services.AddScoped<IChannelSettingsRepository, ChannelSettingsRepository>();
        services.AddScoped<IOutputDeviceSettingsRepository, OutputDeviceSettingsRepository>();
        services.AddScoped<IPlayLogRepository, PlayLogRepository>();
        services.AddScoped<IUserSettingsRepository, UserSettingsRepository>();
        services.AddSingleton<PlayoutPersistenceService>();

        return services;
    }

    private sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
    {
        public static readonly SqliteBusyTimeoutInterceptor Instance = new();

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
            => ConfigureBusyTimeout(connection);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            ConfigureBusyTimeout(connection);
            return Task.CompletedTask;
        }

        private static void ConfigureBusyTimeout(DbConnection connection)
        {
            try
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA busy_timeout=5000;";
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore if provider does not support SQLite pragmas
            }
        }
    }
}
using InstaStream.Core.Domain;
using System.Linq.Expressions;

namespace InstaStream.Core.Interfaces;

public interface IRepository<T> where T : class
{
    Task<T?> GetByIdAsync(Guid id);
    Task<IEnumerable<T>> GetAllAsync();
    Task<IEnumerable<T>> FindAsync(Expression<Func<T, bool>> predicate);
    Task<T> AddAsync(T entity);
    Task<T> UpdateAsync(T entity);
    Task DeleteAsync(Guid id);
    Task<int> SaveChangesAsync();
}

public interface IMediaItemRepository : IRepository<MediaItem>
{
    Task<IEnumerable<MediaItem>> GetByTypeAsync(MediaType type);
    Task<IEnumerable<MediaItem>> GetByTagsAsync(string tags);
    Task<IEnumerable<MediaItem>> SearchAsync(string query);
    Task<IEnumerable<MediaItem>> GetMissingAsync();
    Task<IEnumerable<MediaItem>> GetCorruptAsync();
    Task<MediaItem?> GetByPathAsync(string filePath);
}

public interface IPlaylistRepository : IRepository<Playlist>
{
    Task<Playlist?> GetWithItemsAsync(Guid id);
    Task<IEnumerable<Playlist>> GetWithItemCountAsync();
    Task ReorderItemsAsync(Guid playlistId, IEnumerable<Guid> itemIds);
}

public interface IPlaylistItemRepository : IRepository<PlaylistItem>
{
    Task<IEnumerable<PlaylistItem>> GetByPlaylistAsync(Guid playlistId);
    Task<int> GetMaxOrderAsync(Guid playlistId);
}

public interface ICGTemplateRepository : IRepository<CGTemplate>
{
    Task<CGTemplate?> GetByNameAsync(string name);
}

public interface IScheduleRepository : IRepository<ScheduleEntry>
{
    Task<IEnumerable<ScheduleEntry>> GetActiveAsync();
    Task<IEnumerable<ScheduleEntry>> GetByDateRangeAsync(DateTime from, DateTime to);
    Task<IEnumerable<ScheduleEntry>> GetByPlaylistAsync(Guid playlistId);
    Task<ScheduleEntry?> GetNextScheduledAsync(DateTime after);
}

public interface IAdBreakRepository : IRepository<AdBreak>
{
    Task<IEnumerable<AdBreak>> GetEnabledAsync();
}

public interface IChannelSettingsRepository : IRepository<ChannelSettings>
{
    Task<ChannelSettings?> GetCurrentAsync();
}

public interface IOutputDeviceSettingsRepository : IRepository<OutputDeviceSettings>
{
    Task<IEnumerable<OutputDeviceSettings>> GetEnabledAsync();
    Task<OutputDeviceSettings?> GetPrimaryAsync();
}

public interface IPlayLogRepository : IRepository<PlayLogEntry>
{
    Task<IEnumerable<PlayLogEntry>> GetByDateRangeAsync(DateTime from, DateTime to);
    Task<IEnumerable<PlayLogEntry>> GetByMediaItemAsync(Guid mediaItemId);
    Task<IEnumerable<PlayLogEntry>> GetByPlaylistAsync(Guid playlistId);
    Task<long> GetCountAsync(DateTime from, DateTime to);
}

public interface IUserSettingsRepository : IRepository<UserSettings>
{
    Task<UserSettings?> GetByUsernameAsync(string username);
}

public interface IUnitOfWork : IDisposable
{
    IMediaItemRepository MediaItems { get; }
    IPlaylistRepository Playlists { get; }
    IPlaylistItemRepository PlaylistItems { get; }
    ICGTemplateRepository CGTemplates { get; }
    IScheduleRepository Schedule { get; }
    IAdBreakRepository AdBreaks { get; }
    IChannelSettingsRepository ChannelSettings { get; }
    IOutputDeviceSettingsRepository OutputDevices { get; }
    IPlayLogRepository PlayLogs { get; }
    IUserSettingsRepository Users { get; }
    Task<int> SaveChangesAsync();
    Task BeginTransactionAsync();
    Task CommitTransactionAsync();
    Task RollbackTransactionAsync();
}
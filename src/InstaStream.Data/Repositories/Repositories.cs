using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Data.EntityFramework;

namespace InstaStream.Data.Repositories;

public class Repository<T> : IRepository<T> where T : class
{
    protected readonly InstaStreamDbContext _context;
    protected readonly DbSet<T> _dbSet;

    /// <summary>
    /// When true, repository operations automatically invoke SaveChangesAsync immediately.
    /// When false (such as within a UnitOfWork transaction), persistence is deferred until SaveChangesAsync is explicitly called.
    /// </summary>
    public bool AutoSave { get; set; } = true;

    public Repository(InstaStreamDbContext context)
    {
        _context = context;
        _dbSet = context.Set<T>();
    }

    public virtual async Task<T?> GetByIdAsync(Guid id)
        => await _dbSet.FindAsync(id);

    public virtual async Task<IEnumerable<T>> GetAllAsync()
        => await _dbSet.ToListAsync();

    public virtual async Task<IEnumerable<T>> FindAsync(Expression<Func<T, bool>> predicate)
        => await _dbSet.Where(predicate).ToListAsync();

    public virtual async Task<T> AddAsync(T entity)
    {
        await _dbSet.AddAsync(entity);
        if (AutoSave)
        {
            await _context.SaveChangesAsync();
        }
        return entity;
    }

    public virtual async Task<T> UpdateAsync(T entity)
    {
        _dbSet.Update(entity);
        if (AutoSave)
        {
            await _context.SaveChangesAsync();
        }
        return entity;
    }

    public virtual async Task DeleteAsync(Guid id)
    {
        var entity = await GetByIdAsync(id);
        if (entity != null)
        {
            _dbSet.Remove(entity);
            if (AutoSave)
            {
                await _context.SaveChangesAsync();
            }
        }
    }

    public virtual async Task<int> SaveChangesAsync()
        => await _context.SaveChangesAsync();
}

public class MediaItemRepository : Repository<MediaItem>, IMediaItemRepository
{
    public MediaItemRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<IEnumerable<MediaItem>> GetByTypeAsync(MediaType type)
        => await _dbSet.Where(e => e.MediaType == type).ToListAsync();

    public async Task<IEnumerable<MediaItem>> GetByTagsAsync(string tags)
        => await _dbSet.Where(e => e.Tags != null && e.Tags.Contains(tags)).ToListAsync();

    public async Task<IEnumerable<MediaItem>> SearchAsync(string query)
        => await _dbSet.Where(e => e.Name.Contains(query) || (e.Tags != null && e.Tags.Contains(query)) || (e.Notes != null && e.Notes.Contains(query))).ToListAsync();

    public async Task<IEnumerable<MediaItem>> GetMissingAsync()
        => await _dbSet.Where(e => e.IsMissing).ToListAsync();

    public async Task<IEnumerable<MediaItem>> GetCorruptAsync()
        => await _dbSet.Where(e => e.IsCorrupt).ToListAsync();

    public async Task<MediaItem?> GetByPathAsync(string filePath)
        => await _dbSet.FirstOrDefaultAsync(e => e.FilePath == filePath);
}

public class PlaylistRepository : Repository<Playlist>, IPlaylistRepository
{
    public PlaylistRepository(InstaStreamDbContext context) : base(context) { }

    /// <summary>
    /// Retrieves a playlist by its ID along with its items.
    /// Crucially distinguishes an empty playlist (which returns the Playlist with an empty Items collection)
    /// from a missing playlist (which returns null).
    /// </summary>
    public async Task<Playlist?> GetWithItemsAsync(Guid id)
    {
        return await _context.Playlists
            .Include(p => p.Items.OrderBy(i => i.Order))
            .ThenInclude(i => i.MediaItem)
            .Include(p => p.Items)
            .ThenInclude(i => i.CGTemplate)
            .FirstOrDefaultAsync(p => p.Id == id);
    }

    public async Task<IEnumerable<Playlist>> GetWithItemCountAsync()
    {
        return await _context.Playlists
            .Include(p => p.Items)
            .ThenInclude(i => i.MediaItem)
            .ToListAsync();
    }

    /// <summary>
    /// Validates and reorders items in the specified playlist.
    /// Ensures that all input IDs belong to the playlist, eliminates duplicates, and assigns contiguous 0-based orders.
    /// </summary>
    public async Task ReorderItemsAsync(Guid playlistId, IEnumerable<Guid> itemIds)
    {
        if (itemIds == null) throw new ArgumentNullException(nameof(itemIds));

        var playlist = await _context.Playlists.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == playlistId);
        if (playlist == null)
        {
            throw new KeyNotFoundException($"Playlist with ID '{playlistId}' was not found.");
        }

        var existingItems = playlist.Items.ToDictionary(i => i.Id);
        var requestedList = itemIds.Distinct().ToList();

        // Validate that all specified item IDs actually belong to this playlist
        foreach (var id in requestedList)
        {
            if (!existingItems.ContainsKey(id))
            {
                throw new ArgumentException($"Item ID '{id}' does not belong to playlist '{playlistId}'.", nameof(itemIds));
            }
        }

        var order = 0;
        // Apply specified sequence to requested items
        foreach (var id in requestedList)
        {
            existingItems[id].Order = order++;
        }

        // Any remaining items not specified in reorder list are preserved at the end sequentially
        foreach (var remaining in existingItems.Values.Where(i => !requestedList.Contains(i.Id)).OrderBy(i => i.Order))
        {
            remaining.Order = order++;
        }

        playlist.ModifiedAt = DateTime.UtcNow;

        if (AutoSave)
        {
            await _context.SaveChangesAsync();
        }
    }
}

public class PlaylistItemRepository : Repository<PlaylistItem>, IPlaylistItemRepository
{
    public PlaylistItemRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<IEnumerable<PlaylistItem>> GetByPlaylistAsync(Guid playlistId)
        => await _context.PlaylistItems.Where(i => i.PlaylistId == playlistId).OrderBy(i => i.Order).ToListAsync();

    public async Task<int> GetMaxOrderAsync(Guid playlistId)
        => await _context.PlaylistItems.Where(i => i.PlaylistId == playlistId).MaxAsync(i => (int?)i.Order) ?? -1;
}

public class CGTemplateRepository : Repository<CGTemplate>, ICGTemplateRepository
{
    public CGTemplateRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<CGTemplate?> GetByNameAsync(string name)
        => await _dbSet.FirstOrDefaultAsync(e => e.Name == name);
}

public class ScheduleRepository : Repository<ScheduleEntry>, IScheduleRepository
{
    public ScheduleRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<IEnumerable<ScheduleEntry>> GetActiveAsync()
        => await _dbSet.Where(e => e.IsActive).ToListAsync();

    public async Task<IEnumerable<ScheduleEntry>> GetByDateRangeAsync(DateTime from, DateTime to)
        => await _dbSet.Where(e => e.StartTime >= from && e.StartTime <= to).ToListAsync();

    public async Task<IEnumerable<ScheduleEntry>> GetByPlaylistAsync(Guid playlistId)
        => await _dbSet.Where(e => e.PlaylistId == playlistId).ToListAsync();

    public async Task<ScheduleEntry?> GetNextScheduledAsync(DateTime after)
        => await _dbSet.Where(e => e.IsActive && e.StartTime > after).OrderBy(e => e.StartTime).FirstOrDefaultAsync();
}

public class AdBreakRepository : Repository<AdBreak>, IAdBreakRepository
{
    public AdBreakRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<IEnumerable<AdBreak>> GetEnabledAsync()
        => await _dbSet.Where(e => e.IsEnabled).ToListAsync();
}

public class ChannelSettingsRepository : Repository<ChannelSettings>, IChannelSettingsRepository
{
    public ChannelSettingsRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<ChannelSettings?> GetCurrentAsync()
        => await _dbSet.FirstOrDefaultAsync();
}

public class OutputDeviceSettingsRepository : Repository<OutputDeviceSettings>, IOutputDeviceSettingsRepository
{
    public OutputDeviceSettingsRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<IEnumerable<OutputDeviceSettings>> GetEnabledAsync()
        => await _dbSet.Where(e => e.IsEnabled).ToListAsync();

    public async Task<OutputDeviceSettings?> GetPrimaryAsync()
        => await _dbSet.FirstOrDefaultAsync(e => e.IsPrimary);
}

public class PlayLogRepository : Repository<PlayLogEntry>, IPlayLogRepository
{
    public PlayLogRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<IEnumerable<PlayLogEntry>> GetByDateRangeAsync(DateTime from, DateTime to)
        => await _dbSet.Where(e => e.ActualStartTime >= from && e.ActualStartTime <= to).OrderByDescending(e => e.ActualStartTime).ToListAsync();

    public async Task<IEnumerable<PlayLogEntry>> GetByMediaItemAsync(Guid mediaItemId)
        => await _dbSet.Where(e => e.MediaItemId == mediaItemId).OrderByDescending(e => e.ActualStartTime).ToListAsync();

    public async Task<IEnumerable<PlayLogEntry>> GetByPlaylistAsync(Guid playlistId)
        => await _dbSet.Where(e => e.PlaylistId == playlistId).OrderByDescending(e => e.ActualStartTime).ToListAsync();

    public async Task<long> GetCountAsync(DateTime from, DateTime to)
        => await _dbSet.CountAsync(e => e.ActualStartTime >= from && e.ActualStartTime <= to);
}

public class UserSettingsRepository : Repository<UserSettings>, IUserSettingsRepository
{
    public UserSettingsRepository(InstaStreamDbContext context) : base(context) { }

    public async Task<UserSettings?> GetByUsernameAsync(string username)
        => await _dbSet.FirstOrDefaultAsync(e => e.Username == username);
}

public class UnitOfWork : IUnitOfWork
{
    private readonly InstaStreamDbContext _context;
    private IDbContextTransaction? _transaction;

    public IMediaItemRepository MediaItems { get; }
    public IPlaylistRepository Playlists { get; }
    public IPlaylistItemRepository PlaylistItems { get; }
    public ICGTemplateRepository CGTemplates { get; }
    public IScheduleRepository Schedule { get; }
    public IAdBreakRepository AdBreaks { get; }
    public IChannelSettingsRepository ChannelSettings { get; }
    public IOutputDeviceSettingsRepository OutputDevices { get; }
    public IPlayLogRepository PlayLogs { get; }
    public IUserSettingsRepository Users { get; }

    public UnitOfWork(InstaStreamDbContext context)
    {
        _context = context;
        // In UnitOfWork, AutoSave is false so changes are coordinated in atomic batches/transactions
        MediaItems = new MediaItemRepository(context) { AutoSave = false };
        Playlists = new PlaylistRepository(context) { AutoSave = false };
        PlaylistItems = new PlaylistItemRepository(context) { AutoSave = false };
        CGTemplates = new CGTemplateRepository(context) { AutoSave = false };
        Schedule = new ScheduleRepository(context) { AutoSave = false };
        AdBreaks = new AdBreakRepository(context) { AutoSave = false };
        ChannelSettings = new ChannelSettingsRepository(context) { AutoSave = false };
        OutputDevices = new OutputDeviceSettingsRepository(context) { AutoSave = false };
        PlayLogs = new PlayLogRepository(context) { AutoSave = false };
        Users = new UserSettingsRepository(context) { AutoSave = false };
    }

    public async Task<int> SaveChangesAsync()
        => await _context.SaveChangesAsync();

    public async Task BeginTransactionAsync()
        => _transaction = await _context.Database.BeginTransactionAsync();

    public async Task CommitTransactionAsync()
    {
        if (_transaction != null)
        {
            await _context.SaveChangesAsync();
            await _transaction.CommitAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }
    }

    public async Task RollbackTransactionAsync()
    {
        if (_transaction != null)
        {
            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }
    }

    public void Dispose()
    {
        _transaction?.Dispose();
        _context.Dispose();
    }
}

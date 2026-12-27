using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FMBot.Bot.Extensions;
using FMBot.Bot.Models;
using FMBot.Bot.Models.TemplateOptions;
using FMBot.Bot.Resources;
using FMBot.Bot.Services.WhoKnows;
using FMBot.Domain;
using FMBot.Domain.Enums;
using FMBot.Domain.Extensions;
using FMBot.Domain.Interfaces;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using FMBot.Persistence.EntityFrameWork;
using FMBot.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NetCord;
using NetCord.Gateway;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using NetCord.Services.Commands;
using Npgsql;
using Serilog;
using User = FMBot.Persistence.Domain.Models.User;

namespace FMBot.Bot.Services;

public class UserService
{
    private readonly IMemoryCache _cache;
    private readonly IDbContextFactory<FMBotDbContext> _contextFactory;
    private readonly IDataSourceFactory _dataSourceFactory;
    private readonly BotSettings _botSettings;
    private readonly CountryService _countryService;
    private readonly PlayService _playService;
    private readonly WhoKnowsArtistService _whoKnowsArtistService;
    private readonly WhoKnowsAlbumService _whoKnowsAlbumService;
    private readonly WhoKnowsTrackService _whoKnowsTrackService;
    private readonly FriendsService _friendsService;
    private readonly AdminService _adminService;
    private readonly TemplateService _templateService;
    private readonly ShardedGatewayClient _client;
    private readonly HttpClient _httpClient;
    private readonly EurovisionService _eurovisionService;
    private readonly IndexService _indexService;

    private readonly Core.UserLookup _userLookup;

    public UserService(IMemoryCache cache,
        IDbContextFactory<FMBotDbContext> contextFactory,
        IDataSourceFactory dataSourceFactory,
        IOptions<BotSettings> botSettings,
        CountryService countryService,
        PlayService playService,
        WhoKnowsArtistService whoKnowsArtistService,
        WhoKnowsAlbumService whoKnowsAlbumService,
        WhoKnowsTrackService whoKnowsTrackService,
        FriendsService friendsService,
        AdminService adminService,
        TemplateService templateService,
        ShardedGatewayClient client,
        HttpClient httpClient,
        EurovisionService eurovisionService,
        Core.UserLookup userLookup,
        IndexService indexService)
    {
        this._cache = cache;
        this._userLookup = userLookup;
        this._contextFactory = contextFactory;
        this._dataSourceFactory = dataSourceFactory;
        this._countryService = countryService;
        this._playService = playService;
        this._whoKnowsArtistService = whoKnowsArtistService;
        this._whoKnowsAlbumService = whoKnowsAlbumService;
        this._whoKnowsTrackService = whoKnowsTrackService;
        this._friendsService = friendsService;
        this._adminService = adminService;
        this._templateService = templateService;
        this._client = client;
        this._httpClient = httpClient;
        this._eurovisionService = eurovisionService;
        this._indexService = indexService;
        this._botSettings = botSettings.Value;
    }

    public async Task<User> GetUserSettingsAsync(NetCord.User discordUser)
    {
        return await GetUserAsync(discordUser.Id);
    }

    public async Task<User> GetUserAsync(ulong discordUserId)
    {
        var discordUserIdCacheKey = UserDiscordIdCacheKey(discordUserId);

        if (this._cache.TryGetValue(discordUserIdCacheKey, out User user))
        {
            return user;
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        user = await db.Users
            .AsNoTracking()
            .Include(u => u.FmSetting)
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);

        if (user != null)
        {
            var cacheTime = TimeSpan.FromSeconds(5);

            this._cache.Set(UserInternalIdCacheKey(user.UserId), user, cacheTime);
            this._cache.Set(UserLastFmCacheKey(user.UserNameLastFM), user, cacheTime);
            this._cache.Set(discordUserIdCacheKey, user, cacheTime);

            if (!PublicProperties.RegisteredUsers.ContainsKey(user.DiscordUserId))
            {
                PublicProperties.RegisteredUsers.TryAdd(user.DiscordUserId, user.UserId);
            }
        }

        return user;
    }

    public void RemoveUserFromCache(User user)
    {
        this._cache.Remove(UserInternalIdCacheKey(user.UserId));
        this._cache.Remove(UserDiscordIdCacheKey(user.DiscordUserId));
        this._cache.Remove(UserLastFmCacheKey(user.UserNameLastFM));
    }

    public async Task<DMChannel> GetDmChannel(NetCord.User discordUser)
    {
        var dmChannel = await discordUser.GetDMChannelAsync();

        await using var db = await this._contextFactory.CreateDbContextAsync();
        await db.Users
            .Where(w => w.DiscordUserId == discordUser.Id && w.DmChannelId != dmChannel.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.DmChannelId, dmChannel.Id));

        return dmChannel;
    }

    public static string UserInternalIdCacheKey(int userId)
    {
        return Core.UserLookup.UserInternalIdCacheKey(userId);
    }

    public static string UserDiscordIdCacheKey(ulong discordUserId)
    {
        return Core.UserLookup.UserDiscordIdCacheKey(discordUserId);
    }

    public static string UserLastFmCacheKey(string userNameLastFm)
    {
        return Core.UserLookup.UserLastFmCacheKey(userNameLastFm);
    }

    public async Task<User> GetUserOrTempUser(NetCord.User discordUser)
    {
        if (this._cache.TryGetValue(TempUserCacheKey(discordUser.Id), out string lastFmUserName))
        {
            return new User
            {
                UserNameLastFM = lastFmUserName,
                DiscordUserId = discordUser.Id,
                SessionKeyLastFm = "tempuser"
            };
        }

        return await GetUserAsync(discordUser.Id);
    }

    private static string TempUserCacheKey(ulong discordUserId)
    {
        return $"tempuser-{discordUserId}";
    }

    private static string LoginCompletedCacheKey(ulong discordUserId)
    {
        return $"login-completed-{discordUserId}";
    }

    public async Task<User> GetUserForIdAsync(int userId)
    {
        return await this._userLookup.GetUserForIdAsync(userId);
    }

    public async Task<User> GetUserWithDiscogs(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .Include(i => i.FmSetting)
            .Include(i => i.UserDiscogs)
            .Include(i => i.DiscogsReleases)
            .ThenInclude(i => i.Release)
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);
    }

    public async Task<bool> UserRegisteredAsync(NetCord.User discordUser)
    {
        var user = await GetUserAsync(discordUser.Id);

        return user != null;
    }

    public async Task<bool> UserBlockedAsync(ulong discordUserId)
    {
        var user = await GetUserAsync(discordUserId);

        if (user?.Blocked == true)
        {
            return true;
        }

        if (user?.UserNameLastFM != null)
        {
            var blockedUsernames = await GetBlockedUsernamesAsync();
            return blockedUsernames.Contains(user.UserNameLastFM);
        }

        return false;
    }

    private async Task<HashSet<string>> GetBlockedUsernamesAsync()
    {
        const string cacheKey = "blocked-usernames";

        if (this._cache.TryGetValue(cacheKey, out HashSet<string> cachedBlockedUsernames))
        {
            return cachedBlockedUsernames;
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var blockedUsernames = await db.Users
            .AsNoTracking()
            .Where(u => u.Blocked == true && u.UserNameLastFM != null)
            .Select(u => u.UserNameLastFM)
            .ToListAsync();

        var blockedUsernamesHashSet = new HashSet<string>(blockedUsernames, StringComparer.OrdinalIgnoreCase);

        this._cache.Set(cacheKey, blockedUsernamesHashSet, TimeSpan.FromMinutes(5));

        return blockedUsernamesHashSet;
    }

    public async Task<NetCord.User> GetUserFromDiscord(ulong discordUserId)
    {
        return await this._client.GetUserAsync(discordUserId);
    }

    public async Task<bool> UserHasSessionAsync(NetCord.User discordUser)
    {
        var user = await GetUserSettingsAsync(discordUser);

        return !string.IsNullOrEmpty(user?.SessionKeyLastFm);
    }

    public async Task<bool> UserIsSupporter(NetCord.User discordUser)
    {
        var user = await GetUserSettingsAsync(discordUser);

        return SupporterService.IsSupporter(user?.UserType);
    }

    public async Task<Dictionary<int, User>> GetMultipleUsers(HashSet<int> userIds)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .AsNoTracking()
            .Where(w => userIds.Contains(w.UserId))
            .ToDictionaryAsync(d => d.UserId, d => d);
    }

    public async Task UpdateUserLastUsedAsync(ulong discordUserId)
    {
        try
        {
            await using var db = await this._contextFactory.CreateDbContextAsync();
            var now = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);

            var returningUsers = await db.Users
                .Where(w => w.DiscordUserId == discordUserId && w.LastUsed < now.AddDays(-365))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.LastUsed, now));

            await db.Users
                .Where(w => w.DiscordUserId == discordUserId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.LastUsed, now));

            if (returningUsers > 0)
            {
                var user = await GetUserAsync(discordUserId);
                Log.Information("Returning user {userId} / {discordUserId} - Starting full index", user.UserId, discordUserId);
                _ = this._indexService.IndexUser(user);
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "Something went wrong while attempting to update user {discordUserId} last used",
                discordUserId);
        }
    }

    public async Task InsertCommandInteractionAsync(CommandContext context, string commandName, CommandResponse? commandResponse = null)
    {
        PublicProperties.UsedCommandDiscordUserIds.TryAdd(context.Message.Id, context.User.Id);

        var user = await GetUserSettingsAsync(context.User);
        if (user == null)
        {
            return;
        }

        try
        {
            var interaction = new UserInteraction
            {
                Timestamp = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
                CommandContent = context.Message.Content,
                CommandName = commandName,
                UserId = user.UserId,
                DiscordGuildId = context.Guild?.Id,
                DiscordChannelId = context.Channel?.Id,
                DiscordId = context.Message.Id,
                Type = UserInteractionType.TextCommand,
                Response = commandResponse ?? CommandResponse.Incomplete
            };

            await using var db = await this._contextFactory.CreateDbContextAsync();
            await db.UserInteractions.AddAsync(interaction);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            Log.Error(e, "InsertCommandInteractionAsync: Error while inserting user interaction");
        }
    }

    public async Task InsertSlashCommandInteractionAsync(ApplicationCommandContext context, string commandName, CommandResponse? commandResponse = null)
    {
        PublicProperties.UsedCommandDiscordUserIds.TryAdd(context.Interaction.Id, context.User.Id);

        var user = await GetUserSettingsAsync(context.User);
        if (user == null)
        {
            return;
        }

        try
        {
            var options = new Dictionary<string, string>();
            if (context.Interaction is SlashCommandInteraction slashCommand)
            {
                foreach (var option in slashCommand.Data.Options)
                {
                    options.Add(option.Name, option.Value?.ToString());
                }
            }

            var interaction = new UserInteraction
            {
                Timestamp = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
                CommandName = commandName,
                CommandOptions = options.Any() ? options : null,
                UserId = user.UserId,
                DiscordGuildId = context.Guild?.Id,
                DiscordChannelId = context.Channel?.Id,
                DiscordId = context.Interaction.Id,
                Type = context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                       !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall)
                    ? UserInteractionType.SlashCommandUser
                    : UserInteractionType.SlashCommandGuild,
                Response = commandResponse ?? CommandResponse.Incomplete
            };

            await using var db = await this._contextFactory.CreateDbContextAsync();
            await db.UserInteractions.AddAsync(interaction);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            Log.Error(e, "InsertSlashCommandInteractionAsync: Error while inserting user interaction");
        }
    }

    public async Task InsertAndCompleteInteractionAsync(
        ulong discordId,
        ulong discordUserId,
        string commandName,
        CommandResponse commandResponse,
        ulong? guildId = null,
        ulong? channelId = null,
        UserInteractionType type = UserInteractionType.SlashCommandGuild,
        string commandContent = null,
        Dictionary<string, string> commandOptions = null,
        string errorReference = null,
        ReferencedMusic referencedMusic = null,
        ulong? hostMessageId = null)
    {
        PublicProperties.UsedCommandDiscordUserIds.TryAdd(discordId, discordUserId);

        try
        {
            await using var db = await this._contextFactory.CreateDbContextAsync();
            var existingInteraction = await db.UserInteractions
                .FirstOrDefaultAsync(f => f.DiscordId == discordId);

            if (existingInteraction != null)
            {
                existingInteraction.Response = commandResponse;
                if (errorReference != null)
                {
                    existingInteraction.ErrorReferenceId = errorReference;
                }

                db.UserInteractions.Update(existingInteraction);
                await db.SaveChangesAsync();
                return;
            }

            var user = await GetUserAsync(discordUserId);
            if (user == null)
            {
                return;
            }

            var interaction = new UserInteraction
            {
                Timestamp = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
                CommandName = commandName,
                CommandContent = commandContent,
                CommandOptions = commandOptions,
                UserId = user.UserId,
                DiscordGuildId = guildId,
                DiscordChannelId = channelId,
                DiscordId = discordId,
                HostMessageId = hostMessageId,
                Type = type,
                Response = commandResponse,
                ErrorReferenceId = errorReference,
                Artist = referencedMusic?.Artist,
                Album = referencedMusic?.Album,
                Track = referencedMusic?.Track
            };

            await db.UserInteractions.AddAsync(interaction);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            Log.Error(e, "InsertAndCompleteInteractionAsync: Error while inserting/updating user interaction for {discordId}", discordId);
        }
    }

    public async Task UpdateCommandInteractionAsync(
        ulong discordId,
        ulong? responseId = null,
        CommandResponse? commandResponse = null,
        string errorReference = null,
        string artist = null,
        string album = null,
        string track = null,
        bool? hintShown = null)
    {
        try
        {
            await using var db = await this._contextFactory.CreateDbContextAsync();
            var existingInteraction = await db.UserInteractions
                .FirstOrDefaultAsync(f => f.DiscordId == discordId);

            if (existingInteraction == null)
            {
                return;
            }

            if (responseId.HasValue)
            {
                existingInteraction.DiscordResponseId = responseId;
            }

            if (commandResponse.HasValue)
            {
                existingInteraction.Response = commandResponse.Value;
            }

            if (errorReference != null)
            {
                existingInteraction.ErrorReferenceId = errorReference;
            }

            if (artist != null)
            {
                existingInteraction.Artist = artist;
            }

            if (album != null)
            {
                existingInteraction.Album = album;
            }

            if (track != null)
            {
                existingInteraction.Track = track;
            }

            if (hintShown.HasValue)
            {
                existingInteraction.HintShown = hintShown;
            }

            db.UserInteractions.Update(existingInteraction);
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            Log.Error(e, "UpdateCommandInteractionAsync: Error while updating user interaction for {discordId}", discordId);
        }
    }

    public async Task UpdateInteractionContextThroughReference(ulong interactionId, bool updateDelay = false,
        bool updateInternal = true)
    {
        if (updateDelay)
        {
            await Task.Delay(12000);
        }

        if (!PublicProperties.UsedCommandsReferencedMusic.TryGetValue(interactionId, out var value))
        {
            return;
        }

        await UpdateInteractionContext(interactionId, value, updateInternal);
    }

    public async Task UpdateInteractionContext(ulong interactionId, ReferencedMusic responseContext,
        bool updateInternal = true)
    {
        if (updateInternal)
        {
            PublicProperties.UsedCommandsReferencedMusic.TryRemove(interactionId, out _);
            PublicProperties.UsedCommandsReferencedMusic.TryAdd(interactionId, responseContext);
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var existingInteraction =
            await db.UserInteractions.FirstOrDefaultAsync(f => f.DiscordId == interactionId);

        if (existingInteraction != null)
        {
            existingInteraction.Track = responseContext.Track;
            existingInteraction.Album = responseContext.Album;
            existingInteraction.Artist = responseContext.Artist;

            db.UserInteractions.Update(existingInteraction);
            await db.SaveChangesAsync();
        }
    }

    public async Task<List<UserInteraction>> GetUserInteractions(int userId, TimeSettingsModel timeSettings)
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        const string sql = "SELECT * FROM public.user_interactions WHERE user_id = @userId AND " +
                           "\"timestamp\" >= @startDateTime AND \"timestamp\" <= @endDateTime";

        var interactions = await connection.QueryAsync<UserInteraction>(sql, new
        {
            userId = userId,
            startDateTime = timeSettings.StartDateTime,
            endDateTime = timeSettings.EndDateTime
        });

        return interactions.ToList();
    }

    public BotUsageStats CalculateBotStats(List<UserInteraction> interactions)
    {
        if (!interactions.Any())
        {
            return new BotUsageStats
            {
                CommandUsage = new Dictionary<string, int>(),
                TopSearchedArtists = new Dictionary<string, int>(),
                PeakUsageDays = []
            };
        }

        var orderedInteractions = interactions.OrderBy(i => i.Timestamp).ToList();
        const int sessionTimeoutMinutes = 30;

        var stats = new BotUsageStats
        {
            TotalCommands = interactions.Count,

            CommandUsage = interactions
                .GroupBy(i => i.CommandName)
                .Where(w => w.Key != null &&
                            w.Key != "discordsupporters" &&
                            w.Key != "opencollectivesupporters")
                .ToDictionary(g => g.Key, g => g.Count()),
            UniqueArtistsSearched = interactions
                .Where(i => !string.IsNullOrEmpty(i.Artist))
                .Select(i => i.Artist.ToLower())
                .Distinct()
                .Count(),
            UniqueAlbumsSearched = interactions
                .Where(i => !string.IsNullOrEmpty(i.Album))
                .Select(i => i.Album.ToLower())
                .Distinct()
                .Count(),
            UniqueTracksSearched = interactions
                .Where(i => !string.IsNullOrEmpty(i.Track))
                .Select(i => i.Track.ToLower())
                .Distinct()
                .Count(),
            TopSearchedArtists = interactions
                .Where(i => !string.IsNullOrEmpty(i.Artist))
                .GroupBy(i => i.Artist, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase),
            ServersUsedIn = interactions
                .Where(i => i.DiscordGuildId.HasValue)
                .Select(i => i.DiscordGuildId.Value)
                .Distinct()
                .Count(),
            ActivityByHour = interactions
                .GroupBy(i => i.Timestamp.Hour)
                .ToDictionary(g => g.Key, g => g.Count()),
            ErrorRate = interactions.Count > 0
                ? (decimal)interactions.Count(i => !string.IsNullOrEmpty(i.ErrorReferenceId)) / interactions.Count * 100
                : 0,
            MostActiveDay = interactions
                .GroupBy(i => i.Timestamp.Date)
                .OrderByDescending(g => g.Count())
                .First()
                .Key,
            MostActiveHour = interactions
                .GroupBy(i => i.Timestamp.Hour)
                .OrderByDescending(g => g.Count())
                .First()
                .Key,
            MostActiveDayOfWeek = interactions
                .GroupBy(i => i.Timestamp.DayOfWeek)
                .OrderByDescending(g => g.Count())
                .First()
                .Key,
            TopResponseTypes = interactions
                .GroupBy(i => i.Response)
                .ToDictionary(g => g.Key.ToString(), g => g.Count()),

            // Activity by day of week
            ActivityByDayOfWeek = interactions
                .GroupBy(i => i.Timestamp.DayOfWeek)
                .ToDictionary(g => g.Key, g => g.Count()),

            // Session analysis (group commands within 30 minutes of each other)
            SessionAnalysis = CalculateSessionStats(orderedInteractions, sessionTimeoutMinutes),

            // Total unique items searched (combined artists/albums/tracks)
            TotalUniqueSearches = interactions
                .Select(i => new
                {
                    SearchKey = $"{i.Artist?.ToLower()}|{i.Album?.ToLower()}|{i.Track?.ToLower()}"
                })
                .Where(s => s.SearchKey != "||")
                .Select(s => s.SearchKey)
                .Distinct()
                .Count(),

            // Average commands per session
            AverageCommandsPerSession = CalculateAverageCommandsPerSession(orderedInteractions, sessionTimeoutMinutes),

            // Common command combinations (commands used within 5 minutes of each other)
            CommandCombinations = CalculateCommandCombinations(orderedInteractions),

            // Average time between commands
            AverageTimeBetweenCommands = CalculateAverageTimeBetweenCommands(orderedInteractions),

            // Longest streak of daily bot usage
            LongestCommandStreak = CalculateLongestStreak(orderedInteractions),

            // Peak usage days (top 5 days with most activity)
            PeakUsageDays = interactions
                .GroupBy(i => i.Timestamp.Date)
                .Select(g => (g.Key, g.Count()))
                .OrderByDescending(x => x.Item2)
                .Take(3)
                .ToList()
        };

        return stats;
    }

    private static Dictionary<TimeSpan, int> CalculateSessionStats(List<UserInteraction> orderedInteractions,
        int sessionTimeoutMinutes)
    {
        var sessions = new List<TimeSpan>();
        DateTime? sessionStart = null;
        DateTime? lastCommand = null;

        foreach (var interaction in orderedInteractions)
        {
            if (!sessionStart.HasValue)
            {
                sessionStart = interaction.Timestamp;
            }
            else if (lastCommand.HasValue &&
                     (interaction.Timestamp - lastCommand.Value).TotalMinutes > sessionTimeoutMinutes)
            {
                sessions.Add(lastCommand.Value - sessionStart.Value);
                sessionStart = interaction.Timestamp;
            }

            lastCommand = interaction.Timestamp;
        }

        if (sessionStart.HasValue && lastCommand.HasValue)
        {
            sessions.Add(lastCommand.Value - sessionStart.Value);
        }

        return sessions
            .GroupBy(s => TimeSpan.FromMinutes(Math.Floor(s.TotalMinutes / 15) * 15))
            .ToDictionary(g => g.Key, g => g.Count());
    }

    private static float CalculateAverageCommandsPerSession(List<UserInteraction> orderedInteractions,
        int sessionTimeoutMinutes)
    {
        var sessionCounts = new List<int>();
        var currentSession = new List<UserInteraction>();

        foreach (var interaction in orderedInteractions)
        {
            if (!currentSession.Any() || (interaction.Timestamp - currentSession.Last().Timestamp).TotalMinutes <=
                sessionTimeoutMinutes)
            {
                currentSession.Add(interaction);
            }
            else
            {
                sessionCounts.Add(currentSession.Count);
                currentSession = new List<UserInteraction> { interaction };
            }
        }

        if (currentSession.Any())
        {
            sessionCounts.Add(currentSession.Count);
        }

        return (float)(sessionCounts.Any() ? sessionCounts.Average() : 0);
    }

    private static Dictionary<string, List<string>> CalculateCommandCombinations(List<UserInteraction> orderedInteractions)
    {
        var combinations = new Dictionary<string, List<string>>();
        const int combinationTimeWindowMinutes = 5;

        for (int i = 0; i < orderedInteractions.Count - 1; i++)
        {
            var current = orderedInteractions[i];
            var next = orderedInteractions[i + 1];

            if ((next.Timestamp - current.Timestamp).TotalMinutes <= combinationTimeWindowMinutes &&
                current.CommandName != null && next.CommandName != null)
            {
                if (!combinations.ContainsKey(current.CommandName))
                {
                    combinations[current.CommandName] = new List<string>();
                }

                combinations[current.CommandName].Add(next.CommandName);
            }
        }

        return combinations;
    }

    private static TimeSpan CalculateAverageTimeBetweenCommands(List<UserInteraction> orderedInteractions)
    {
        var timeDiffs = new List<TimeSpan>();
        for (int i = 0; i < orderedInteractions.Count - 1; i++)
        {
            var diff = orderedInteractions[i + 1].Timestamp - orderedInteractions[i].Timestamp;
            if (diff.TotalHours <= 24) // Only consider commands within 24 hours of each other
            {
                timeDiffs.Add(diff);
            }
        }

        return timeDiffs.Any()
            ? TimeSpan.FromTicks((long)timeDiffs.Average(t => t.Ticks))
            : TimeSpan.Zero;
    }

    private static int CalculateLongestStreak(List<UserInteraction> orderedInteractions)
    {
        var dates = orderedInteractions
            .Select(i => i.Timestamp.Date)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        int currentStreak = 1;
        int maxStreak = 1;

        for (int i = 1; i < dates.Count; i++)
        {
            if ((dates[i] - dates[i - 1]).Days == 1)
            {
                currentStreak++;
                maxStreak = Math.Max(maxStreak, currentStreak);
            }
            else
            {
                currentStreak = 1;
            }
        }

        return maxStreak;
    }

    public async Task<bool> InteractionExists(ulong contextMessageId)
    {
        if (PublicProperties.UsedCommandsResponseMessageId.ContainsKey(contextMessageId))
        {
            return true;
        }

        const string sql =
            "SELECT * FROM public.user_interactions WHERE discord_id = @lookupId AND discord_response_id IS NOT NULL";

        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        var interaction = await connection.QueryFirstOrDefaultAsync<UserInteraction>(sql, new
        {
            lookupId = (decimal)contextMessageId
        });

        if (interaction == null || !interaction.DiscordResponseId.HasValue)
        {
            return false;
        }

        PublicProperties.UsedCommandsResponseMessageId.TryAdd(contextMessageId, interaction.DiscordResponseId.Value);
        return true;
    }

    public async Task<ReferencedMusic> GetReferencedMusic(ulong lookupId)
    {
        const string sql =
            "SELECT * FROM public.user_interactions WHERE discord_id = @lookupId OR discord_response_id = @lookupId ";

        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        var interaction = await connection.QueryFirstOrDefaultAsync<UserInteraction>(sql, new
        {
            lookupId = (decimal)lookupId
        });

        if (interaction is { Artist: not null })
        {
            return new ReferencedMusic
            {
                Artist = interaction.Artist,
                Album = interaction.Album,
                Track = interaction.Track
            };
        }

        return null;
    }

    public async Task<int?> GetReferencedUserId(ulong lookupId)
    {
        const string sql =
            "SELECT user_id FROM public.user_interactions WHERE discord_id = @lookupId OR discord_response_id = @lookupId LIMIT 1";

        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        return await connection.QueryFirstOrDefaultAsync<int?>(sql, new
        {
            lookupId = (decimal)lookupId
        });
    }

    public async Task<UserInteraction> GetMessageIdToDelete(ulong lookupId)
    {
        const string sql =
            "SELECT * FROM public.user_interactions WHERE discord_id = @lookupId OR discord_response_id = @lookupId ";

        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        return await connection.QueryFirstOrDefaultAsync<UserInteraction>(sql, new
        {
            lookupId = (decimal)lookupId
        });
    }

    public async Task<int> GetCommandExecutedAmount(int userId, string command, DateTime filterDateTime)
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        const string sql = "SELECT count(*)::int " +
                           "FROM public.user_interactions " +
                           "WHERE user_id = @userId " +
                           "AND command_name = @command " +
                           "AND \"timestamp\" >= @filterDateTime " +
                           "AND response = @response";

        return await connection.ExecuteScalarAsync<int>(sql, new
        {
            userId,
            command,
            filterDateTime,
            response = (int)CommandResponse.Ok
        });
    }

    public async Task<bool> HintShownBefore(int userId, string command)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.UserInteractions
            .AnyAsync(c => c.UserId == userId &&
                           c.Response == CommandResponse.Ok &&
                           c.CommandName == command &&
                           c.HintShown == true);
    }

    public async Task SetUserReactionsAsync(int userId, string[] reactions)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstAsync(f => f.UserId == userId);

        user.EmoteReactions = reactions;

        db.Entry(user).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);
    }

    public async Task<User> GetUserWithFriendsAsync(NetCord.User discordUser)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .Include(i => i.Friends)
            .ThenInclude(i => i.FriendUser)
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUser.Id);
    }

    public async Task<User> GetUserWithFriendsAsync(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .Include(i => i.Friends)
            .ThenInclude(i => i.FriendUser)
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);
    }

    public async Task<List<UserWithId>> GetAllDiscordUserIds()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var twoYears = DateTime.UtcNow.AddYears(-2);
        return await db.Users
            .AsNoTracking()
            .Where(w => w.LastUsed.HasValue && w.LastUsed >= twoYears)
            .Select(s => new UserWithId(s.DiscordUserId, s.UserId))
            .ToListAsync();
    }

    public record UserWithId(ulong DiscordUserId, int UserId);

    public async Task<User> GetFullUserAsync(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var query = db.Users
            .Include(i => i.FmSetting)
            .Include(i => i.UserDiscogs)
            .Include(i => i.Friends)
            .Include(i => i.FriendedByUsers);

        return await query
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);
    }

    public static async Task<string> GetNameAsync(NetCord.Gateway.Guild guild, NetCord.User user)
    {
        if (guild == null)
        {
            return user.GetDisplayName();
        }

        if (guild.Users.TryGetValue(user.Id, out var guildUser))
        {
            return guildUser.GetDisplayName();
        }

        return user.GetDisplayName();
    }

    public static async Task<Color> GetAccentColor(User user, NetCord.Gateway.Guild guild)
    {
        return await GetCustomAccentColor(user, guild) ?? DiscordConstants.LastFmColorRed;
    }

    public static async Task<Color?> GetCustomAccentColor(User user, NetCord.Gateway.Guild guild)
    {
        var fmSetting = user.FmSetting;
        if (fmSetting?.AccentColor == FmAccentColor.Custom &&
            SupporterService.IsSupporter(user.UserType) &&
            ColorExtensions.TryParseHexColor(fmSetting.CustomColor, out var customColor))
        {
            return customColor;
        }

        if (fmSetting?.AccentColor == FmAccentColor.RoleColor &&
            SupporterService.IsSupporter(user.UserType))
        {
            return await GetRoleColor(user, guild);
        }

        return null;
    }

    public static async Task<Color?> GetRoleColor(User user, NetCord.Gateway.Guild guild)
    {
        if (guild == null)
        {
            return null;
        }

        guild.Users.TryGetValue(user.DiscordUserId, out var guildUser);
        if (guildUser == null)
        {
            guildUser = await guild.GetUserAsync(user.DiscordUserId);
        }

        return GetHighestRoleColor(guild, guildUser);
    }

    public static Color? GetHighestRoleColor(NetCord.Gateway.Guild guild, NetCord.GuildUser guildUser)
    {
        Color? result = null;
        var highestPosition = -1;

        foreach (var roleId in guildUser.RoleIds)
        {
            if (!guild.Roles.TryGetValue(roleId, out var role))
            {
                continue;
            }

            if (role.Colors.PrimaryColor.RawValue != 0 && role.RawPosition > highestPosition)
            {
                highestPosition = role.RawPosition;
                result = role.Colors.PrimaryColor;
            }
        }

        return result;
    }

    public async Task<UserType> GetRankAsync(NetCord.User discordUser)
    {
        var user = await GetUserSettingsAsync(discordUser);

        return user?.UserType ?? UserType.User;
    }

    public async Task<string> GetUserTitleAsync(CommandContext context)
    {
        var name = await GetNameAsync(context.Guild, context.User);
        var userType = await GetRankAsync(context.User);

        var title = name;

        title += $"{userType.UserTypeToIcon()}";

        return title;
    }

    public async Task<string> GetUserTitleAsync(NetCord.Gateway.Guild guild, NetCord.User user)
    {
        var name = await GetNameAsync(guild, user);
        var userType = await GetRankAsync(user);

        var title = name;

        title += $"{userType.UserTypeToIcon()}";

        return title;
    }

    public async Task<string> GetUserTitleAsync(NetCord.Gateway.Guild guild, NetCord.User user, string url)
    {
        var name = await GetNameAsync(guild, user);
        var userType = await GetRankAsync(user);

        return $"{DiscordStringExtensions.MarkdownLink(name, url)}{userType.UserTypeToIcon()}";
    }

    public async Task<StringBuilder> GetFooterAsync(
        FmFooterOption footerOptions,
        UserSettingsModel userSettings,
        RecentTrack currentTrack,
        RecentTrack previousTrack,
        long totalScrobbles,
        ContextModel contextModel,
        Track dbTrack,
        Album dbAlbum,
        Persistence.Domain.Models.Guild guild = null,
        IDictionary<int, FullGuildUser> guildUsers = null,
        bool useSmallText = true)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();
        DefaultTypeMap.MatchNamesWithUnderscores = true;

        var footerContext = new TemplateContext
        {
            UserService = this,
            CurrentTrack = currentTrack,
            DbTrack = dbTrack,
            DbAlbum = dbAlbum,
            PreviousTrack = previousTrack,
            Connection = connection,
            Guild = guild,
            GuildUsers = guildUsers,
            WhoKnowsTrackService = this._whoKnowsTrackService,
            WhoKnowsAlbumService = this._whoKnowsAlbumService,
            WhoKnowsArtistService = this._whoKnowsArtistService,
            EurovisionService = this._eurovisionService,
            CountryService = this._countryService,
            PlayService = this._playService,
            UserSettings = userSettings,
            TotalScrobbles = totalScrobbles,
            DiscordContextGuild = contextModel.DiscordGuild,
            DiscordContextUser = contextModel.DiscordUser,
            NumberFormat = contextModel.NumberFormat,
            Localizer = contextModel.Localizer
        };

        var footer = await TemplateService.GetFooterAsync(footerOptions, footerContext);
        return CreateFooter(footer, footerContext.Genres, useSmallText);
    }

    public async Task<TemplateService.TemplateResult> GetTemplateFmAsync(
        int userId,
        UserSettingsModel userSettings,
        RecentTrack currentTrack,
        RecentTrack previousTrack,
        long totalScrobbles,
        NumberFormat numberFormat,
        Localizer localizer,
        Persistence.Domain.Models.Guild guild = null,
        IDictionary<int, FullGuildUser> guildUsers = null)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();
        DefaultTypeMap.MatchNamesWithUnderscores = true;

        var footerContext = new TemplateContext
        {
            UserService = this,
            CurrentTrack = currentTrack,
            PreviousTrack = previousTrack,
            Connection = connection,
            Guild = guild,
            GuildUsers = guildUsers,
            WhoKnowsTrackService = this._whoKnowsTrackService,
            WhoKnowsAlbumService = this._whoKnowsAlbumService,
            WhoKnowsArtistService = this._whoKnowsArtistService,
            CountryService = this._countryService,
            PlayService = this._playService,
            UserSettings = userSettings,
            TotalScrobbles = totalScrobbles,
            NumberFormat = numberFormat,
            Localizer = localizer
        };

        return await this._templateService.GetTemplateFmAsync(userId, footerContext);
    }

    private static StringBuilder CreateFooter(IReadOnlyList<string> options, string genres, bool useSmallText = true)
    {
        var footer = new StringBuilder();
        var prefix = useSmallText ? "-# " : "";
        const int maxLineLength = 70;
        const string separator = " · ";

        var genresAdded = false;
        if (genres != null && options.Count > 2)
        {
            footer.Append(prefix);
            footer.AppendLine(genres);
            genresAdded = true;
        }

        var lineLength = 0;
        for (var index = 0; index < options.Count; index++)
        {
            var option = options[index];

            if (string.IsNullOrWhiteSpace(option))
            {
                continue;
            }

            if (lineLength == 0)
            {
                footer.Append(prefix);
                footer.Append(option);
                lineLength = option.Length;
            }
            else if (lineLength + separator.Length + option.Length > maxLineLength)
            {
                footer.AppendLine();
                footer.Append(prefix);
                footer.Append(option);
                lineLength = option.Length;
            }
            else
            {
                footer.Append(separator);
                footer.Append(option);
                lineLength += separator.Length + option.Length;
            }
        }

        if (footer.Length > 0)
        {
            footer.AppendLine();
        }

        if (!genresAdded && genres != null)
        {
            footer.Append(prefix);
            footer.AppendLine(genres);
        }

        return footer;
    }

    public static (string promo, string header, string description) GetIndexCompletedUserStats(User user,
        IndexedUserStats stats, NumberFormat numberFormat, Localizer localizer)
    {
        var description = new StringBuilder();
        string promo = null;

        if (stats == null)
        {
            return (null, localizer.Translate("update.fullUpdateFailed"), null);
        }

        string header;
        if (stats.UpdateError == true)
        {
            header = localizer.Translate("update.lastfmUpdateError", ("user", user.UserNameLastFM));
            if (stats.FailedUpdates.HasFlag(UpdateType.Full))
            {
                description.AppendLine(localizer.Translate("update.errorUserInfo"));
            }

            if (stats.FailedUpdates.HasFlag(UpdateType.Artists))
            {
                description.AppendLine(localizer.Translate("update.errorTopArtists"));
            }

            if (stats.FailedUpdates.HasFlag(UpdateType.Albums))
            {
                description.AppendLine(localizer.Translate("update.errorTopAlbums"));
            }

            if (stats.FailedUpdates.HasFlag(UpdateType.Tracks))
            {
                description.AppendLine(localizer.Translate("update.errorTopTracks"));
            }

            description.AppendLine(localizer.Translate("update.tryAgainLater"));
        }
        else
        {
            header = localizer.Translate("update.fullyUpdated", ("user", user.UserNameLastFM));
            description.AppendLine(localizer.Translate("update.cachedFollowing"));

            if (user.UserType == UserType.User)
            {
                if (stats.PlayCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsLastPlays", stats.PlayCount.Value));
                }

                if (stats.ArtistCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsTopArtists", stats.ArtistCount.Value));
                }

                if (stats.AlbumCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsTopAlbums", stats.AlbumCount.Value));
                }

                if (stats.TrackCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsTopTracks", stats.TrackCount.Value));
                }
            }
            else
            {
                if (stats.PlayCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsFullPlays", stats.PlayCount.Value));
                }

                if (stats.ArtistCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsFullArtists", stats.ArtistCount.Value));
                }

                if (stats.AlbumCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsFullAlbums", stats.AlbumCount.Value));
                }

                if (stats.TrackCount.HasValue)
                {
                    description.AppendLine(localizer.TranslateCount("update.statsFullTracks", stats.TrackCount.Value));
                }

                if (stats.ImportCount != null)
                {
                    description.AppendLine();
                    description.AppendLine(localizer.Translate("update.importTotal",
                        ("importCount", stats.ImportCount.Format(numberFormat)),
                        ("totalCount", stats.TotalCount.Format(numberFormat))));
                }
            }

            if (user.UserType == UserType.User &&
                (stats.PlayCount >= Constants.NonSupporterMaxSavedPlays - 100 ||
                 stats.TrackCount >= 5900 ||
                 stats.AlbumCount >= 4900 ||
                 stats.ArtistCount >= 3900))
            {
                promo = localizer.Translate("update.supporterPromoHistory");
            }
        }

        return (promo, header, description.ToString());
    }

    private async Task AddOrUpdateUser(NetCord.User discordUser, User newUserSettings)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUser.Id);

        if (user == null)
        {
            var newUser = new User
            {
                DiscordUserId = discordUser.Id,
                UserType = UserType.User,
                UserNameLastFM = newUserSettings.UserNameLastFM,
                SessionKeyLastFm = newUserSettings.SessionKeyLastFm,
                DataSource = DataSource.LastFm,
                PrivacyLevel = PrivacyLevel.Server,
            };

            await db.Users.AddAsync(newUser);

            try
            {
                await db.SaveChangesAsync();
            }
            catch (Exception e)
            {
                Log.Error(e, "Error in SetLastFM");
                throw;
            }

            var createdUser = await db.Users.FirstOrDefaultAsync(f => f.DiscordUserId == discordUser.Id);
            if (createdUser != null)
            {
                PublicProperties.RegisteredUsers.TryAdd(createdUser.DiscordUserId, createdUser.UserId);
            }
        }
        else
        {
            user.UserNameLastFM = newUserSettings.UserNameLastFM;
            user.Mode = newUserSettings.Mode;
            user.WhoKnowsMode = newUserSettings.WhoKnowsMode;
            user.SessionKeyLastFm = newUserSettings.SessionKeyLastFm;

            db.Update(user);

            await db.SaveChangesAsync();

            RemoveUserFromCache(user);
        }
    }

    public enum LoginStatus
    {
        Success,
        TooManyAccounts,
        TimedOut,
        Superseded
    }

    public async Task<(LoginStatus Status, int AltCount)> GetAndStoreAuthSession(NetCord.User contextUser, string token)
    {
        Log.Information("LastfmAuth: Login session starting for {user} | {discordUserId}", contextUser.Username,
            contextUser.Id);

        var loginStarted = DateTime.UtcNow;

        for (var i = 0; i < 44; i++)
        {
            await Task.Delay(GetLoginAttemptDelay(i));

            if (this._cache.TryGetValue(LoginCompletedCacheKey(contextUser.Id), out DateTime loginCompleted) &&
                loginCompleted > loginStarted)
            {
                return (LoginStatus.Superseded, 0);
            }

            var authSession = await this._dataSourceFactory.GetAuthSession(token);

            if (authSession.Success)
            {
                var userSettings = new User
                {
                    UserNameLastFM = authSession.Content.Session.Name,
                    DataSource = DataSource.LastFm,
                    SessionKeyLastFm = authSession.Content.Session.Key,
                };

                Log.Information(
                    "LastfmAuth: User {userName} logged in with auth session (discordUserId: {discordUserId})",
                    authSession.Content.Session.Name, contextUser.Id);

                await using var db = await this._contextFactory.CreateDbContextAsync();
                var existingUserCount = await db.Users
                    .AsQueryable()
                    .Where(w => w.UserNameLastFM.ToUpper() == userSettings.UserNameLastFM.ToUpper())
                    .CountAsync();

                this._cache.Set(LoginCompletedCacheKey(contextUser.Id), DateTime.UtcNow, TimeSpan.FromMinutes(10));

                if (existingUserCount > Constants.MaxAlts)
                {
                    this._cache.Set(TempUserCacheKey(contextUser.Id), authSession.Content.Session.Name);
                    Log.Information(
                        "LastfmAuth: Too many accounts already connected to {userName} - {altCount} alts (discordUserId: {discordUserId})",
                        userSettings.UserNameLastFM, existingUserCount, contextUser.Id);
                    return (LoginStatus.TooManyAccounts, existingUserCount);
                }

                this._cache.Remove(TempUserCacheKey(contextUser.Id));
                await AddOrUpdateUser(contextUser, userSettings);
                return (LoginStatus.Success, 0);
            }

        }

        Log.Information("LastfmAuth: Login timed out or auth not successful (discordUserId: {discordUserId})",
            contextUser.Id);
        return (LoginStatus.TimedOut, 0);
    }

    private static int GetLoginAttemptDelay(int attempt)
    {
        return attempt switch
        {
            < 10 => 3000,
            < 20 => 5000,
            < 28 => 8000,
            _ => 14000
        };
    }

    public async Task<PrivacyLevel> SetPrivacyLevel(int userId, PrivacyLevel privacyLevel)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var user = await db.Users.FirstAsync(f => f.UserId == userId);

        user.PrivacyLevel = privacyLevel;
        db.Entry(user).State = EntityState.Modified;

        db.Update(user);

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);

        return user.PrivacyLevel;
    }

    public async Task<string> SetTimeZone(int userId, string timeZone)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var user = await db.Users.FirstAsync(f => f.UserId == userId);

        if (timeZone == "null")
        {
            timeZone = null;
        }

        user.TimeZone = timeZone;
        db.Entry(user).State = EntityState.Modified;

        db.Update(user);

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);

        return user.TimeZone;
    }

    public async Task<NumberFormat> SetNumberFormat(int userId, NumberFormat numberFormat)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var user = await db.Users.FirstAsync(f => f.UserId == userId);

        user.NumberFormat = numberFormat;
        db.Entry(user).State = EntityState.Modified;

        db.Update(user);

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);

        return user.NumberFormat.Value;
    }

    public async Task<User> SetDataSource(User userToUpdate, DataSource dataSource)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users.FirstAsync(f => f.UserId == userToUpdate.UserId);

        userToUpdate.DataSource = dataSource;

        user.DataSource = dataSource;
        db.Entry(user).State = EntityState.Modified;

        db.Update(user);

        await db.SaveChangesAsync();

        RemoveUserFromCache(userToUpdate);

        return user;
    }

    public async Task SetWhoKnowsMode(User userToUpdate, WhoKnowsResponseMode mode)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users.FirstAsync(f => f.UserId == userToUpdate.UserId);

        user.WhoKnowsMode = mode;

        db.Update(user);
        db.Entry(user).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);
    }

    public async Task SetGraphType(User userToUpdate, GraphType graphType)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users.FirstAsync(f => f.UserId == userToUpdate.UserId);

        user.GraphType = graphType;

        db.Update(user);
        db.Entry(user).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);
    }

    public async Task SetGraphColor(User userToUpdate, GraphColor graphColor, string customHex = null)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users.FirstAsync(f => f.UserId == userToUpdate.UserId);

        user.GraphColor = graphColor;
        if (customHex != null)
        {
            user.GraphCustomColor = customHex;
        }

        db.Update(user);
        db.Entry(user).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);
    }

    public async Task SetCoverType(User userToUpdate, CoverType coverType)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users.FirstAsync(f => f.UserId == userToUpdate.UserId);

        user.CoverType = coverType;

        db.Update(user);
        db.Entry(user).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);
    }

    public async Task SetTopListMode(User userToUpdate, ResponseMode mode)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users.FirstAsync(f => f.UserId == userToUpdate.UserId);

        user.Mode = mode;

        db.Update(user);
        db.Entry(user).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(user);
    }

    public async Task DeleteUser(int userId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        try
        {
            var user = await db.Users
                .AsQueryable()
                .FirstOrDefaultAsync(f => f.UserId == userId);

            if (user == null)
            {
                return;
            }

            await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
            await connection.OpenAsync();

            await using var deleteRelatedTables = new NpgsqlCommand(
                $"DELETE FROM public.user_artists WHERE user_id = {user.UserId}; " +
                $"DELETE FROM public.user_albums WHERE user_id = {user.UserId}; " +
                $"DELETE FROM public.user_tracks WHERE user_id = {user.UserId}; " +
                $"DELETE FROM public.friends WHERE user_id = {user.UserId} OR friend_user_id = {user.UserId}; " +
                $"UPDATE public.featured_logs SET user_id = NULL WHERE user_id = {user.UserId}; " +
                $"DELETE FROM public.user_tokens WHERE discord_user_id = {user.DiscordUserId} " +
                $"AND NOT EXISTS (SELECT 1 FROM public.users WHERE discord_user_id = {user.DiscordUserId} AND user_id <> {user.UserId}); ",
                connection);

            await deleteRelatedTables.ExecuteNonQueryAsync();

            db.Users.Remove(user);

            await db.SaveChangesAsync();

            RemoveUserFromCache(user);

            PublicProperties.RegisteredUsers.TryRemove(user.DiscordUserId, out _);

            Log.Information("Deleted user {userId} - {discordUserId} - {userNameLastFm}", user.UserId,
                user.DiscordUserId, user.UserNameLastFM);
        }
        catch (Exception e)
        {
            Log.Error(e, "Error while deleting user!");
        }
    }

    public async Task<bool?> ToggleRymAsync(User user)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var userToUpdate = await db.Users.FindAsync(user.UserId);

        if (userToUpdate.RymEnabled != true)
        {
            userToUpdate.RymEnabled = true;
        }
        else
        {
            userToUpdate.RymEnabled = false;
        }

        db.Update(userToUpdate);
        db.Entry(userToUpdate).State = EntityState.Modified;

        await db.SaveChangesAsync();

        RemoveUserFromCache(userToUpdate);

        return userToUpdate.RymEnabled;
    }

    public async Task ToggleBotScrobblingAsync(int userId, bool? disabled)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var user = await db.Users.FirstAsync(f => f.UserId == userId);

        user.MusicBotTrackingDisabled = disabled;
        db.Entry(user).State = EntityState.Modified;

        db.Update(user);

        RemoveUserFromCache(user);

        await db.SaveChangesAsync();
    }

    public async Task<int> GetTotalUserCountAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .AsQueryable()
            .CountAsync();
    }

    public async Task<int> GetTotalActiveUserCountAsync(int daysToGoBack)
    {
        var filterDate = DateTime.UtcNow.AddDays(-daysToGoBack);

        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .AsQueryable()
            .CountAsync(c => c.LastUsed != null &&
                             c.LastUsed >= filterDate);
    }

    public async Task<int> GetTotalAuthorizedUserCountAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .AsQueryable()
            .Where(w => w.SessionKeyLastFm != null)
            .CountAsync();
    }

    public async Task<int> GetTotalGroupedLastfmUserCountAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Users
            .AsQueryable()
            .GroupBy(g => g.UserNameLastFM)
            .CountAsync();
    }

    public async Task<int> DeleteInactiveUsers()
    {
        var deletedInactiveUsers = 0;

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var inactiveUsers = await db.InactiveUserLog
            .AsQueryable()
            .Include(i => i.User)
            .Where(w => w.ResponseStatus == ResponseStatus.MissingParameters)
            .GroupBy(g => g.UserId)
            .ToListAsync();

        foreach (var inactiveUser in inactiveUsers)
        {
            if (inactiveUser.First().User != null && (inactiveUser.First().User.LastUsed == null ||
                                                      inactiveUser.First().User.LastUsed <
                                                      DateTime.UtcNow.AddDays(-30)))
            {
                var userExists =
                    await this._dataSourceFactory.LastFmUserExistsAsync(inactiveUser.First().UserNameLastFM, true);
                var profile =
                    await this._dataSourceFactory.GetLfmUserInfoAsync(inactiveUser.First().UserNameLastFM);

                if (!userExists && profile == null)
                {
                    await this._friendsService.RemoveAllFriendsAsync(inactiveUser.Key);
                    await this._friendsService.RemoveUserFromOtherFriendsAsync(inactiveUser.Key);

                    await DeleteUser(inactiveUser.Key);

                    Log.Information("DeleteInactiveUsers: User {userNameLastFm} | {userId} | {discordUserId} deleted",
                        inactiveUser.First().User.UserNameLastFM, inactiveUser.Key,
                        inactiveUser.First().User.DiscordUserId);
                    deletedInactiveUsers++;

                    var otherUsers =
                        await this._adminService.GetUsersWithLfmUsernameAsync(inactiveUser.First().User.UserNameLastFM);
                    foreach (var otherUser in otherUsers.Where(w =>
                                 w.UserId != inactiveUser.Key &&
                                 (w.LastUsed == null || w.LastUsed < DateTime.UtcNow.AddDays(-30))))
                    {
                        await this._friendsService.RemoveAllFriendsAsync(otherUser.UserId);
                        await this._friendsService.RemoveUserFromOtherFriendsAsync(otherUser.UserId);

                        await DeleteUser(otherUser.UserId);

                        Log.Information(
                            "DeleteInactiveUsers: OtherUser {userNameLastFm} | {userId} | {discordUserId} deleted",
                            otherUser.UserNameLastFM, otherUser.UserId, otherUser.DiscordUserId);
                        deletedInactiveUsers++;
                    }
                }
                else
                {
                    Log.Information("DeleteInactiveUsers: User {userNameLastFm} exists, so deletion cancelled",
                        inactiveUser.First().User.UserNameLastFM);
                }

                Thread.Sleep(800);
            }
        }

        return deletedInactiveUsers;
    }

    public async Task<int> DeleteOldDuplicateUsers()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var counter = 0;

        var groupedUsers = await db.Users
            .GroupBy(g => g.UserNameLastFM)
            .ToListAsync();

        var usersWithTooManyAccounts = groupedUsers
            .Where(w => w.Count() > 1 &&
                        w.All(a => a.UserType == UserType.User) &&
                        w.Any(a => a.LastUsed > DateTime.UtcNow.AddMonths(-18)));

        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        foreach (var groupedUser in usersWithTooManyAccounts)
        {
            var lastUsedAccount = groupedUser.OrderByDescending(o => o.LastUsed).First();

            var anyDeleted = false;
            foreach (var oldUnusedAccount in groupedUser
                         .Where(w => w.LastUsed == null || w.LastUsed < DateTime.UtcNow.AddMonths(-18)))
            {
                await PlayRepository.MoveFeaturedLogs(oldUnusedAccount.UserId, lastUsedAccount.UserId, connection);
                await PlayRepository.MoveFriends(oldUnusedAccount.UserId, lastUsedAccount.UserId, connection);

                await this._friendsService.RemoveAllFriendsAsync(oldUnusedAccount.UserId);
                await DeleteUser(oldUnusedAccount.UserId);

                Log.Information(
                    "DeleteOldDuplicateUsers: User {userNameLastFm} | {userId} | {discordUserId} - Last used {lastUsed}",
                    oldUnusedAccount.UserNameLastFM, oldUnusedAccount.UserId, oldUnusedAccount.DiscordUserId,
                    oldUnusedAccount.LastUsed);
                counter++;
                anyDeleted = true;
            }

            if (anyDeleted)
            {
                Log.Information(
                    "DeleteOldDuplicateUsers: Main {userNameLastFm} | {userId} | {discordUserId} - Last used {lastUsed}",
                    lastUsedAccount.UserNameLastFM, lastUsedAccount.UserId, lastUsedAccount.DiscordUserId,
                    lastUsedAccount.LastUsed);
            }
        }

        await connection.CloseAsync();

        return counter;
    }

    public async Task<int> PrunePlaysForInactiveUsers()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var counter = 0;

        var before = DateTime.UtcNow.AddMonths(-12);
        var after = DateTime.UtcNow.AddMonths(-24);
        var inactiveUsers = await db.Users
            .Where(w => w.UserType == UserType.User)
            .Where(w => w.LastUsed != null && w.LastUsed > after && w.LastUsed < before)
            .OrderBy(o => o.UserNameLastFM)
            .ToListAsync();

        Log.Information("PrunePlaysForInactiveUsers: Found {count} inactive users", inactiveUsers.Count);

        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        foreach (var inactiveUser in inactiveUsers)
        {
            Log.Information("PrunePlaysForInactiveUsers: #{counter} - Pruning for {userId} - {discordUserId} - {userNameLastFm}", counter,
                inactiveUser.UserId, inactiveUser.DiscordUserId, inactiveUser.UserNameLastFM);
            await PlayRepository.PruneUserPlaysToRecentOnly(inactiveUser.UserId, connection);
            counter++;
        }

        await connection.CloseAsync();

        Log.Information("PrunePlaysForInactiveUsers: Pruned {count} inactive users", inactiveUsers.Count);

        return counter;
    }

    public async Task<bool> HasLinkedRole(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.UserTokens.AnyAsync(f =>
            f.DiscordUserId == discordUserId && f.Service == TokenService.Discord);
    }

    public async Task<bool> UserHasSpotifyConnectedAsync(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.UserTokens.AnyAsync(f =>
            f.DiscordUserId == discordUserId && f.Service == TokenService.Spotify);
    }

    public async Task<bool> SpotifyConnectionStillExpired(string lastFmUserName)
    {
        var cacheKey = $"spotify-connection-expired-{lastFmUserName.ToLower()}";

        if (this._cache.TryGetValue(cacheKey, out bool cachedExpired))
        {
            return cachedExpired;
        }

        var userInfo = await this._dataSourceFactory.GetLfmUserInfoAsync(lastFmUserName);

        if (userInfo == null)
        {
            return false;
        }

        var expired = userInfo.SpotifyExpiryEstimateUnix.HasValue &&
                      DateTime.UnixEpoch.AddSeconds(userInfo.SpotifyExpiryEstimateUnix.Value) < DateTime.UtcNow;

        this._cache.Set(cacheKey, expired, expired ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1));

        return expired;
    }

    public async Task UpdateLinkedRole(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var botType = BotTypeExtension.GetBotType(this._client.GetCurrentUser()!.Id);
        var userToken =
            await db.UserTokens.FirstOrDefaultAsync(f =>
                f.BotType == botType && f.DiscordUserId == discordUserId &&
                f.Service == TokenService.Discord);

        if (userToken == null)
        {
            return;
        }

        if (DateTime.UtcNow >= userToken.TokenExpiresAt)
        {
            var refreshed = await RefreshDiscordToken(userToken, db);
            if (!refreshed)
            {
                return;
            }
        }

        var userSettings = await db.Users.FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);
        if (userSettings == null)
        {
            return;
        }

        try
        {
            using var client = new RestClient(new BearerToken(userToken.AccessToken));

            DateTimeOffset registeredDate =
                TimeZoneInfo.ConvertTime((DateTime)userSettings.RegisteredLastFm.GetValueOrDefault(), TimeZoneInfo.Utc);

            var properties = new ApplicationRoleConnectionProperties
            {
                PlatformName = "Last.fm",
                PlatformUsername = userSettings.UserNameLastFM,
                Metadata = new Dictionary<string, string>
                {
                    { "total_scrobbles", ((int)userSettings.TotalPlaycount.GetValueOrDefault()).ToString() },
                    { "registered", registeredDate.ToString("o") }
                }
            };

            await client.UpdateCurrentUserApplicationRoleConnectionAsync(
                this._botSettings.Discord.ApplicationId.GetValueOrDefault(), properties);

            Log.Information("Updated linked roles for {discordUserId}", discordUserId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to update linked role for Discord user {UserId}", discordUserId);
        }
    }

    private async Task<bool> RefreshDiscordToken(UserToken userToken, FMBotDbContext db)
    {
        try
        {
            Log.Information("Refreshing discord token for {discordUserId}", userToken.DiscordUserId);

            var requestContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "client_id", this._botSettings.Discord.ApplicationId.ToString() },
                { "client_secret", this._botSettings.Discord.ClientSecret },
                { "grant_type", "refresh_token" },
                { "refresh_token", userToken.RefreshToken }
            });

            var response = await this._httpClient.PostAsync("https://discord.com/api/oauth2/token", requestContent);

            if (response.IsSuccessStatusCode)
            {
                var jsonResponse = await response.Content.ReadFromJsonAsync<OAuthTokenResponse>();

                userToken.AccessToken = jsonResponse.AccessToken;
                userToken.RefreshToken = jsonResponse.RefreshToken;
                userToken.TokenExpiresAt = DateTime.UtcNow.AddSeconds(jsonResponse.ExpiresIn);
                userToken.LastUpdated = DateTime.UtcNow;

                db.Update(userToken);

                await db.SaveChangesAsync();
                return true;
            }
            else
            {
                var errorContent = await response.Content.ReadAsStringAsync();

                if (errorContent.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
                {
                    db.UserTokens.Remove(userToken);
                    await db.SaveChangesAsync();
                    Log.Information("Removed discord token for {discordUserId}", userToken.DiscordUserId);
                    return false;
                }

                Log.Error("Failed to refresh Discord token for {discordUserId}: {ErrorContent}",
                    userToken.DiscordUserId, errorContent);
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception while refreshing Discord token for user {discordUserId}", userToken.DiscordUserId);
            return false;
        }
    }

    private class OAuthTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("scope")]
        public string Scope { get; set; }
    }
}

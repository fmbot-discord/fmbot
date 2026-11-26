using System;
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FMBot.Bot.Configurations;
using FMBot.Bot.Extensions;
using FMBot.Bot.Factories;
using FMBot.Bot.Handlers;
using FMBot.Bot.Services.Guild;
using FMBot.Bot.Services.ThirdParty;
using FMBot.Bot.Services.WhoKnows;
using FMBot.Domain;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using Google.Protobuf.WellKnownTypes;
using Hangfire;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetCord;
using NetCord.Gateway;
using Serilog;
using Web.InternalApi;

namespace FMBot.Bot.Services;

[SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
public class TimerService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly UserService _userService;
    private readonly UpdateService _updateService;
    private readonly IndexService _indexService;
    private readonly GuildService _guildService;
    private readonly ShardedGatewayClient _client;
    private readonly WebhookService _webhookService;
    private readonly BotSettings _botSettings;
    private readonly FeaturedService _featuredService;
    private readonly SupporterService _supporterService;
    private readonly IMemoryCache _cache;
    private readonly DiscogsService _discogsService;
    private readonly WhoKnowsFilterService _whoKnowsFilterService;
    private readonly StatusHandler.StatusHandlerClient _statusHandler;
    private readonly BotListService _botListService;
    private readonly EurovisionService _eurovisionService;
    private readonly UpdateQueueHandler _updateQueueHandler;
    private readonly ShortcutService _shortcutService;
    private readonly CrownService _crownService;
    private readonly AutopostService _autopostService;
    private readonly DmNotificationService _dmNotificationService;
    private readonly IServiceProvider _serviceProvider;

    public FeaturedLog CurrentFeatured;

    public TimerService(ShardedGatewayClient client,
        UpdateService updateService,
        UserService userService,
        IndexService indexService,
        GuildService guildService,
        WebhookService webhookService,
        IOptions<BotSettings> botSettings,
        FeaturedService featuredService,
        IMemoryCache cache,
        SupporterService supporterService,
        DiscogsService discogsService,
        WhoKnowsFilterService whoKnowsFilterService,
        StatusHandler.StatusHandlerClient statusHandler,
        HttpClient httpClient,
        BotListService botListService,
        EurovisionService eurovisionService, ShortcutService shortcutService, CrownService crownService,
        AutopostService autopostService,
        DmNotificationService dmNotificationService,
        IServiceProvider serviceProvider)
    {
        this._serviceProvider = serviceProvider;
        this._crownService = crownService;
        this._autopostService = autopostService;
        this._dmNotificationService = dmNotificationService;
        this._client = client;
        this._userService = userService;
        this._indexService = indexService;
        this._guildService = guildService;
        this._webhookService = webhookService;
        this._featuredService = featuredService;
        this._cache = cache;
        this._supporterService = supporterService;
        this._discogsService = discogsService;
        this._whoKnowsFilterService = whoKnowsFilterService;
        this._statusHandler = statusHandler;
        this._httpClient = httpClient;
        this._botListService = botListService;
        this._eurovisionService = eurovisionService;
        this._shortcutService = shortcutService;
        this._updateService = updateService;
        this._botSettings = botSettings.Value;

        this._updateQueueHandler = new UpdateQueueHandler(this._updateService, TimeSpan.FromMilliseconds(200));
    }

    public void QueueJobs()
    {
        Log.Information($"RecurringJob: Adding {nameof(CheckForNewFeatured)}");
        RecurringJob.AddOrUpdate(nameof(CheckForNewFeatured), () => CheckForNewFeatured(), "*/2 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(UpdateStatus)}");
        RecurringJob.AddOrUpdate(nameof(UpdateStatus), () => UpdateStatus(), "* * * * *");

        Log.Information($"RecurringJob: Adding {nameof(UpdateShortcuts)}");
        RecurringJob.AddOrUpdate(nameof(UpdateShortcuts), () => UpdateShortcuts(), "* * * * *");

        Log.Information($"Starting {nameof(UpdateHealthCheck)} loop");
        _ = RunHealthCheckLoop();

        Log.Information($"RecurringJob: Adding {nameof(CheckIfShardsNeedReconnect)}");
        RecurringJob.AddOrUpdate(nameof(CheckIfShardsNeedReconnect), () => CheckIfShardsNeedReconnect(), "*/2 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(ClearUserCache)}");
        RecurringJob.AddOrUpdate(nameof(ClearUserCache), () => ClearUserCache(), "30 */2 * * *");

        Log.Information($"RecurringJob: Adding {nameof(UpdateCacheMetrics)}");
        RecurringJob.AddOrUpdate(nameof(UpdateCacheMetrics), () => UpdateCacheMetrics(), "* * * * *");

        Log.Information($"RecurringJob: Adding {nameof(RefreshPremiumGuilds)}");
        RecurringJob.AddOrUpdate(nameof(RefreshPremiumGuilds), () => RefreshPremiumGuilds(), "* * * * *");

        Log.Information($"RecurringJob: Adding {nameof(CheckForNewGuildFeatureds)}");
        RecurringJob.AddOrUpdate(nameof(CheckForNewGuildFeatureds), () => CheckForNewGuildFeatureds(), "*/5 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(RunScheduledAutoposts)}");
        RecurringJob.AddOrUpdate(nameof(RunScheduledAutoposts), () => RunScheduledAutoposts(), "30 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(ClearInternalLogs)}");
        RecurringJob.AddOrUpdate(nameof(ClearInternalLogs), () => ClearInternalLogs(), "0 8 * * *");

        if (this._botSettings.LastFm.UserIndexFrequencyInDays != null &&
            this._botSettings.LastFm.UserIndexFrequencyInDays != 0 &&
            (ConfigData.Data.Shards == null ||
             ConfigData.Data.Shards.MainInstance == true))
        {
            Log.Information($"RecurringJob: Adding {nameof(AddUsersToIndexQueue)}");
            RecurringJob.AddOrUpdate(nameof(AddUsersToIndexQueue), () => AddUsersToIndexQueue(), "0 8 * * *");
        }
        else
        {
            Log.Warning($"No {nameof(this._botSettings.LastFm.UserIndexFrequencyInDays)} set in config, not queuing user index job");
        }

        if (this._botSettings.LastFm.UserUpdateFrequencyInHours != null &&
            this._botSettings.LastFm.UserUpdateFrequencyInHours != 0 &&
            (ConfigData.Data.Shards == null ||
             ConfigData.Data.Shards.MainInstance == true))
        {
            Log.Information($"RecurringJob: Adding {nameof(AddUsersToUpdateQueue)}");
            RecurringJob.AddOrUpdate(nameof(AddUsersToUpdateQueue), () => AddUsersToUpdateQueue(), "0 6,14 * * *");
        }
        else
        {
            Log.Warning($"No {nameof(this._botSettings.LastFm.UserUpdateFrequencyInHours)} set in config, not queuing user update job");
        }

        MakeSureMasterJobsAreQueued();
    }

    public void MakeSureMasterJobsAreQueued()
    {
        var currentUser = this._client.GetCurrentUser();
        if (currentUser == null)
        {
            Log.Warning("Current user not available yet, scheduling master jobs check for later");
            BackgroundJob.Schedule(() => MakeSureMasterJobsAreQueued(), TimeSpan.FromMinutes(2));
            return;
        }

        if (currentUser.Id == Constants.BotBetaId &&
            (ConfigData.Data.Shards == null ||
             ConfigData.Data.Shards.MainInstance == true))
        {
            Log.Information($"RecurringJob: Adding {nameof(UpdateGlobalWhoKnowsFilters)}");
            RecurringJob.AddOrUpdate(nameof(UpdateGlobalWhoKnowsFilters), () => UpdateGlobalWhoKnowsFilters(), "0 10 * * *");
        }

        if (currentUser.Id != Constants.BotProductionId)
        {
            return;
        }

        Log.Information($"RecurringJob: Adding {nameof(RunAutomaticCrownSeeder)}");
        RecurringJob.AddOrUpdate(nameof(RunAutomaticCrownSeeder), () => RunAutomaticCrownSeeder(), "15 * * * *");

        if (ConfigData.Data.Shards == null ||
            ConfigData.Data.Shards.MainInstance == true)
        {
            Log.Information($"RecurringJob: Adding {nameof(RefreshSpotifyExpiryEstimates)}");
            RecurringJob.AddOrUpdate(nameof(RefreshSpotifyExpiryEstimates), () => RefreshSpotifyExpiryEstimates(), "*/20 * * * *");

            Log.Information($"RecurringJob: Adding {nameof(SendSpotifyExpiryNotifications)}");
            RecurringJob.AddOrUpdate(nameof(SendSpotifyExpiryNotifications), () => SendSpotifyExpiryNotifications(), "30 * * * *");
        }

        var mainGuildConnected = this._client.Any(shard => shard.Cache.Guilds.ContainsKey(ConfigData.Data.Bot.BaseServerId));
        if (mainGuildConnected)
        {
            QueueMasterJobs();
        }
        else
        {
            Log.Information("Main guild not connected, scheduling master jobs check for later");
            BackgroundJob.Schedule(() => MakeSureMasterJobsAreQueued(), TimeSpan.FromMinutes(2));
        }
    }

    public void QueueMasterJobs()
    {
        Log.Warning("Queueing master jobs on instance {instance}", ConfigData.Data.Shards?.InstanceName);

        Log.Information($"RecurringJob: Adding {nameof(UpdateMetrics)}");
        RecurringJob.AddOrUpdate(nameof(UpdateMetrics), () => UpdateMetrics(), "* * * * *");

        Log.Information($"RecurringJob: Adding {nameof(AddLatestDiscordSupporters)}");
        RecurringJob.AddOrUpdate(nameof(AddLatestDiscordSupporters), () => AddLatestDiscordSupporters(), "*/4 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(CheckExpiredDiscordSupporters)}");
        RecurringJob.AddOrUpdate(nameof(CheckExpiredDiscordSupporters), () => CheckExpiredDiscordSupporters(), "0 */3 * * *");

        Log.Information($"RecurringJob: Adding {nameof(CheckExpiredStripeSupporters)}");
        RecurringJob.AddOrUpdate(nameof(CheckExpiredStripeSupporters), () => CheckExpiredStripeSupporters(), "30 */3 * * *");

        Log.Information($"RecurringJob: Adding {nameof(SyncDiscordPremiumGuilds)}");
        RecurringJob.AddOrUpdate(nameof(SyncDiscordPremiumGuilds), () => SyncDiscordPremiumGuilds(), "*/30 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(RemoveLapsedPremiumSettings)}");
        RecurringJob.AddOrUpdate(nameof(RemoveLapsedPremiumSettings), () => RemoveLapsedPremiumSettings(), "45 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(UpdatePremiumGuildPurchaserRoles)}");
        RecurringJob.AddOrUpdate(nameof(UpdatePremiumGuildPurchaserRoles), () => UpdatePremiumGuildPurchaserRoles(), "50 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(PickNewFeatureds)}");
        RecurringJob.AddOrUpdate(nameof(PickNewFeatureds), () => PickNewFeatureds(), "0 12 * * *");

        // Log.Information($"RecurringJob: Adding {nameof(CheckForNewOcSupporters)}");
        // RecurringJob.AddOrUpdate(nameof(CheckForNewOcSupporters), () => CheckForNewOcSupporters(), "*/3 * * * *");
        //
        // Log.Information($"RecurringJob: Adding {nameof(UpdateExistingOcSupporters)}");
        // RecurringJob.AddOrUpdate(nameof(UpdateExistingOcSupporters), () => UpdateExistingOcSupporters(), "0 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(UpdateBotLists)}");
        RecurringJob.AddOrUpdate(nameof(UpdateBotLists), () => UpdateBotLists(), "*/10 * * * *");

        Log.Information($"RecurringJob: Adding {nameof(UpdateDiscogsUsers)}");
        RecurringJob.AddOrUpdate(nameof(UpdateDiscogsUsers), () => UpdateDiscogsUsers(), "0 12 * * *");

        Log.Information($"RecurringJob: Adding {nameof(EnrichMissingMetadata)}");
        RecurringJob.AddOrUpdate(nameof(EnrichMissingMetadata), () => EnrichMissingMetadata(), "*/20 * * * *");
    }

    public async Task UpdateStatus()
    {
        Log.Information($"Running {nameof(UpdateStatus)}");

        try
        {
            if (this.CurrentFeatured?.Status != null)
            {
                var featuredPresence = new PresenceProperties(UserStatusType.DoNotDisturb)
                {
                    Activities =
                    [
                        new UserActivityProperties("Custom Status", UserActivityType.Custom)
                        {
                            State = this.CurrentFeatured.Status
                        }
                    ]
                };

                foreach (var client in this._client)
                {
                    await client.UpdatePresenceAsync(featuredPresence);
                }

                return;
            }

            if (this._client?.Count == null || this._client.Count == 0)
            {
                Log.Information($"Client guild count is null, cancelling {nameof(UpdateStatus)}");
                return;
            }

            Statistics.ConnectedShards.Set(this._client.Count(c => c.Status == WebSocketStatus.Ready));
            Statistics.ConnectedDiscordServerCount.Set(this._client.Sum(shard => shard.Cache.Guilds.Count));

            if (string.IsNullOrEmpty(this._botSettings.Bot.Status) &&
                !string.IsNullOrWhiteSpace(this._botSettings.ApiConfig?.InternalEndpoint))
            {
                string status;
                if (!PublicProperties.IssuesAtLastFm)
                {
                    var overview = await this._statusHandler.GetOverviewAsync(new Empty());

                    status = $"{this._botSettings.Bot.Prefix}fm — fm.bot — {overview.TotalGuilds} servers";
                }
                else
                {
                    status = $"⚠️ Last.fm is currently experiencing issues -> twitter.com/lastfmstatus";
                }

                var newPresence = new PresenceProperties(UserStatusType.DoNotDisturb)
                {
                    Activities =
                    [
                        new UserActivityProperties("Custom Status", UserActivityType.Custom)
                        {
                            State = status
                        }
                    ]
                };

                foreach (var client in this._client)
                {
                    await client.UpdatePresenceAsync(newPresence);
                }
            }
        }
        catch (Exception e)
        {
            Log.Error(e, nameof(UpdateStatus));
            throw;
        }
    }

    public async Task UpdateMetrics()
    {
        Log.Information($"Running {nameof(UpdateMetrics)}");

        UpdateCacheMetrics();

        Statistics.RegisteredUserCount.Set(await this._userService.GetTotalUserCountAsync());
        Statistics.AuthorizedUserCount.Set(await this._userService.GetTotalAuthorizedUserCountAsync());
        Statistics.UniqueUserCount.Set(await this._userService.GetTotalGroupedLastfmUserCountAsync());

        Statistics.RegisteredGuildCount.Set(await this._guildService.GetTotalGuildCountAsync());

        Statistics.ActiveSupporterCount.Set(await this._supporterService.GetActiveSupporterCountAsync());
        Statistics.ActiveDiscordSupporterCount.Set(await this._supporterService.GetActiveDiscordSupporterCountAsync());
        Statistics.ActiveStripeSupporterCount.Set(await this._supporterService.GetActiveStripeSupporterCountAsync());

        Statistics.OneDayActiveUserCount.Set(await this._userService.GetTotalActiveUserCountAsync(1));
        Statistics.SevenDayActiveUserCount.Set(await this._userService.GetTotalActiveUserCountAsync(7));
        Statistics.ThirtyDayActiveUserCount.Set(await this._userService.GetTotalActiveUserCountAsync(30));

        if (!string.IsNullOrWhiteSpace(this._botSettings.ApiConfig?.InternalEndpoint))
        {
            var overview = await this._statusHandler.GetOverviewAsync(new Empty());
            Statistics.TotalDiscordServerCount.Set(overview.TotalGuilds);
        }

        try
        {
            if (this._client?.Count == null || this._client.Count == 0)
            {
                Log.Information($"Client guild count is null, cancelling {nameof(UpdateMetrics)}");
                return;
            }

            Statistics.ConnectedShards.Set(this._client.Count(c => c.Status == WebSocketStatus.Ready));
            Statistics.ConnectedDiscordServerCount.Set(this._client.Sum(shard => shard.Cache.Guilds.Count));
        }
        catch (Exception e)
        {
            Log.Error(e, nameof(UpdateMetrics));
            throw;
        }
    }

    private async Task RunHealthCheckLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        while (await timer.WaitForNextTickAsync())
        {
            try
            {
                await UpdateHealthCheck();
            }
            catch (Exception e)
            {
                Log.Debug(e, $"{nameof(RunHealthCheckLoop)}: {nameof(UpdateHealthCheck)} failed");
            }
        }
    }

    public async Task UpdateHealthCheck()
    {
        Log.Debug($"Running {nameof(UpdateHealthCheck)}");

        try
        {
            Statistics.UpdateQueueSize.Set(_updateQueueHandler.GetQueueSize());

            var allShardsConnected = this._client.All(shard => shard.Status == WebSocketStatus.Ready);

            var currentProcess = Process.GetCurrentProcess();
            var uptime = DateTime.Now - currentProcess.StartTime;
            var currentMemoryUsage = currentProcess.WorkingSet64;

            if (!allShardsConnected && uptime.TotalMinutes >= 1)
            {
                var problematicShards = this._client
                    .Where(s => s.Status != WebSocketStatus.Ready)
                    .Select(s => $"Shard {s.Shard?.Id.ToString() ?? "?"}: {s.Status}")
                    .ToList();

                Log.Warning("Not all shards connected: {problematicShards}", string.Join(", ", problematicShards));
            }

            if (allShardsConnected)
            {
                const string path = "healthcheck";
                await using var fileStream = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }

            if (!string.IsNullOrWhiteSpace(this._botSettings.ApiConfig?.InternalEndpoint))
            {
                var overview = await this._statusHandler.SendHeartbeatAsync(new InstanceHeartbeat
                {
                    InstanceName = ConfigData.Data.Shards?.InstanceName ?? "unknown",
                    ConnectedGuilds = this._client?.Sum(shard => shard.Cache.Guilds.Count) ?? 0,
                    TotalGuilds = this._client?.Sum(shard => shard.Cache.Guilds.Count) ?? 0,
                    ConnectedShards = this._client?.Count(c => c.Status == WebSocketStatus.Ready) ?? 0,
                    TotalShards = this._client?.Count ?? 0,
                    MemoryBytesUsed = currentMemoryUsage
                }, deadline: DateTime.UtcNow.AddSeconds(10));

                if (overview.IssueMode != null)
                {
                    ApplyIssueMode(overview.IssueMode);
                }
            }
        }
        catch (Exception e)
        {
            Log.Error(e, nameof(UpdateHealthCheck));
            throw;
        }
    }

    public async Task<bool> SetIssueModeAsync(bool enabled, string reason)
    {
        if (!string.IsNullOrWhiteSpace(this._botSettings.ApiConfig?.InternalEndpoint))
        {
            try
            {
                var issueMode = await this._statusHandler.SetIssueModeAsync(new IssueMode
                {
                    Enabled = enabled,
                    Reason = reason ?? string.Empty
                }, deadline: DateTime.UtcNow.AddSeconds(10));

                ApplyIssueMode(issueMode);
                return true;
            }
            catch (Exception e)
            {
                Log.Error(e, "Could not share issue mode through InternalApi, only setting it locally");
            }
        }

        PublicProperties.IssuesReason = enabled ? reason : null;
        PublicProperties.IssuesAtLastFm = enabled;
        return false;
    }

    private static void ApplyIssueMode(IssueMode issueMode)
    {
        PublicProperties.IssuesReason = issueMode.Enabled && !string.IsNullOrWhiteSpace(issueMode.Reason)
            ? issueMode.Reason
            : null;
        PublicProperties.IssuesAtLastFm = issueMode.Enabled;
    }

    public async Task AddUsersToIndexQueue()
    {
        if (PublicProperties.IssuesAtLastFm)
        {
            Log.Information($"Skipping {nameof(AddUsersToIndexQueue)} - issues at Last.fm");
            return;
        }

        Log.Information("Getting users to index");
        var timeToIndex = DateTime.UtcNow.AddDays(-365);

        var usersToIndex = (await this._indexService.GetOutdatedUsers(timeToIndex))
            .Take(2000)
            .ToList();

        Log.Information($"Found {usersToIndex.Count} outdated users, adding them to index queue");

        var indexDelay = DateTime.UtcNow;
        var indexCount = 1;

        foreach (var userToUpdate in usersToIndex)
        {
            var updateUserQueueItem = new IndexUserQueueItem
            {
                UserId = userToUpdate.UserId,
                IndexQueue = true
            };

            BackgroundJob.Schedule(() => this._indexService.IndexUser(updateUserQueueItem), indexDelay);
            indexDelay = indexDelay.AddSeconds(20);
            indexCount++;
        }

        Log.Information("Found {usersToIndexCount} outdated users, adding them to index queue - end time {endTime}", indexCount, indexDelay);
    }

    public async Task AddUsersToUpdateQueue()
    {
        Log.Information("Getting users to update");
        var authorizedTimeToUpdate = DateTime.UtcNow.AddHours(-this._botSettings.LastFm.UserUpdateFrequencyInHours.Value);
        var unauthorizedTimeToUpdate = DateTime.UtcNow.AddHours(-(this._botSettings.LastFm.UserUpdateFrequencyInHours.Value + 48));

        var usersToUpdate = await this._updateService.GetOutdatedUsers(authorizedTimeToUpdate, unauthorizedTimeToUpdate);
        Log.Information("Found {usersToUpdateCount} outdated users - adding them to update queue", usersToUpdate.Count);

        Statistics.UpdateOutdatedUsers.Set(usersToUpdate.Count);

        var indexDelay = DateTime.UtcNow;

        var updateCount = 1;
        var indexCount = 1;
        var maxIndexUsers = 1000;

        foreach (var userToUpdate in usersToUpdate)
        {
            if (userToUpdate.LastUpdated < DateTime.UtcNow.AddMonths(-6) && indexCount <= maxIndexUsers)
            {
                var updateUserQueueItem = new IndexUserQueueItem
                {
                    UserId = userToUpdate.UserId,
                    IndexQueue = true
                };

                BackgroundJob.Schedule(() => this._indexService.IndexUser(updateUserQueueItem), indexDelay);
                indexDelay = indexDelay.AddSeconds(25);
                indexCount++;
            }
            else
            {
                var updateUserQueueItem = new UpdateUserQueueItem
                {
                    UserId = userToUpdate.UserId,
                    UpdateQueue = true,
                    GetAccurateTotalPlaycount = false
                };

                _updateQueueHandler.EnqueueUser(updateUserQueueItem);
                updateCount++;
            }
        }

        Log.Information("Starting update queue processing. Queue size: {queueSize}", this._updateQueueHandler.GetQueueSize());

        // Fire and forget - the queue will process until the application shuts down
        _ = Task.Run(async () =>
        {
            try
            {
                await StartProcessingUpdateQueue();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fatal error in update queue processing task");
            }
        });

        Log.Information("Found {usersToIndexCount} outdated users to index - added all to queue - end time {endTime}", indexCount, indexDelay);
        Log.Information("Found {usersToUpdateCount} outdated users to update - added all to queue", updateCount);
    }

    public Task StartProcessingUpdateQueue()
    {
        Log.Information("StartProcessingUpdateQueue called - starting queue processing");
        return _updateQueueHandler.ProcessQueueAsync();
    }

    public async Task LoadCurrentFeatured()
    {
        this.CurrentFeatured = await this._featuredService.GetFeaturedForDateTime(DateTime.UtcNow);
    }

    public async Task CheckForNewFeatured()
    {
        var newFeatured = await this._featuredService.GetFeaturedForDateTime(DateTime.UtcNow);

        if (newFeatured == null)
        {
            Log.Warning("Featured: No new featured ready");
            return;
        }

        if (newFeatured.DateTime == this.CurrentFeatured?.DateTime && newFeatured.HasFeatured)
        {
            return;
        }

        var cached = (string)this._cache.Get("avatar");

        var mainGuildConnected = this._client.Any(shard => shard.Cache.Guilds.ContainsKey(ConfigData.Data.Bot.BaseServerId));
        if (mainGuildConnected && cached != newFeatured.ImageUrl)
        {
            try
            {
                await this._webhookService.ChangeToNewAvatar(this._client, newFeatured.ImageUrl, newFeatured.AlbumName, newFeatured.ArtistName);
                this._cache.Set("avatar", newFeatured.ImageUrl, TimeSpan.FromMinutes(30));
            }
            catch
            {
                // ignored
            }
        }

        if (this._client.GetCurrentUser()!.Id == Constants.BotProductionId && mainGuildConnected && !newFeatured.HasFeatured && newFeatured.NoUpdate != true)
        {
            Log.Information("Featured: Posting new featured to webhooks");

            var albumService = this._serviceProvider.GetRequiredService<AlbumService>();
            var accentColor = await albumService.GetAlbumAccentColor(
                newFeatured.ImageUrl, newFeatured.AlbumName, newFeatured.ArtistName);

            await this._webhookService.PostFeatured(newFeatured, this._client, accentColor);
            await this._featuredService.SetFeatured(newFeatured);

            if (newFeatured.FeaturedMode == FeaturedMode.RecentPlays)
            {
                await this._featuredService.ScrobbleTrack(this._client.GetCurrentUser()!.Id, newFeatured);
            }

            _ = this._webhookService.SendFeaturedWebhooks(newFeatured, accentColor, this._client.Rest);
        }

        Log.Information($"{nameof(CheckForNewFeatured)}: Setting new featured in bot");
        this.CurrentFeatured = await this._featuredService.GetFeaturedForDateTime(DateTime.UtcNow);
    }

    public async Task CheckForNewOcSupporters()
    {
        await this._supporterService.CheckForNewOcSupporters();
    }

    public async Task UpdateExistingOcSupporters()
    {
        await this._supporterService.UpdateExistingOpenCollectiveSupporters();
    }

    public async Task AddLatestDiscordSupporters()
    {
        await this._supporterService.AddLatestDiscordSupporters();
    }

    public async Task CheckExpiredDiscordSupporters()
    {
        await this._supporterService.CheckExpiredDiscordSupporters();
    }

    public async Task CheckExpiredStripeSupporters()
    {
        await this._supporterService.CheckExpiredStripeSupporters();
    }

    public async Task RefreshPremiumGuilds()
    {
        var currentUser = this._client.GetCurrentUser();
        var sendActivationUpdates = currentUser != null &&
                                    currentUser.Id != Constants.BotBetaId &&
                                    (ConfigData.Data.Shards == null ||
                                     ConfigData.Data.Shards.MainInstance == true);

        var addedGuildIds = await this._guildService.RefreshPremiumGuilds(sendActivationUpdates);

        if (addedGuildIds.Count > 0)
        {
            await this._indexService.RefreshGuildUsers(this._client, addedGuildIds);
        }

        if (sendActivationUpdates)
        {
            await this._supporterService.SendPremiumGuildWelcomeMessages();
        }
    }

    public async Task SyncDiscordPremiumGuilds()
    {
        await this._supporterService.SyncDiscordPremiumGuilds();
    }

    public async Task RunAutomaticCrownSeeder()
    {
        await this._crownService.RunAutomaticCrownSeeder();
    }

    public async Task RefreshSpotifyExpiryEstimates()
    {
        await this._dmNotificationService.RefreshSpotifyExpiryEstimates();
    }

    public async Task SendSpotifyExpiryNotifications()
    {
        await this._dmNotificationService.SendSpotifyExpiryNotifications();
    }

    public async Task RunScheduledAutoposts()
    {
        await this._autopostService.RunScheduledAutoposts();
    }

    public async Task RemoveLapsedPremiumSettings()
    {
        await this._guildService.RemoveLapsedPremiumSettings(this._client);
    }

    public async Task UpdatePremiumGuildPurchaserRoles()
    {
        await this._supporterService.UpdatePremiumGuildPurchaserRoles();
    }

    public async Task CheckForNewGuildFeatureds()
    {
        if (PublicProperties.PremiumServers.IsEmpty || this._client.GetCurrentUser() == null)
        {
            return;
        }

        var customFeaturedGuilds = await this._guildService.GetCustomFeaturedGuilds();
        if (customFeaturedGuilds.Count == 0)
        {
            return;
        }

        foreach (var guild in customFeaturedGuilds)
        {
            if (!this._client.Any(shard => shard.Cache.Guilds.ContainsKey(guild.DiscordGuildId)))
            {
                continue;
            }

            await ApplyGuildFeatured(guild);
        }
    }

    public async Task ApplyGuildFeatured(Persistence.Domain.Models.Guild guild)
    {
        try
        {
            var existingFeatured =
                await this._featuredService.GetGuildFeaturedForDateTime(guild, DateTime.UtcNow);

            if (existingFeatured is { HasFeatured: true })
            {
                return;
            }

            var guildFeatured = existingFeatured ??
                                await this._featuredService.NewGuildFeatured(guild, DateTime.UtcNow);

            if (guildFeatured == null)
            {
                Log.Information("GuildFeatured: No featured could be picked for guild {guildId}", guild.GuildId);
                return;
            }

            if (existingFeatured == null)
            {
                await this._featuredService.AddGuildFeatured(guildFeatured);
            }

            await this._webhookService.ChangeToNewGuildAvatar(this._client, guild.DiscordGuildId,
                guildFeatured.ImageUrl, guildFeatured.AlbumName, guildFeatured.ArtistName,
                BuildGuildFeaturedBio(guildFeatured.Description));

            var featuredView = FeaturedService.GuildFeaturedToFeaturedLog(guildFeatured);

            var albumService = this._serviceProvider.GetRequiredService<AlbumService>();
            var accentColor = await albumService.GetAlbumAccentColor(
                guildFeatured.ImageUrl, guildFeatured.AlbumName, guildFeatured.ArtistName);

            await this._webhookService.SendGuildFeaturedWebhooks(guild.GuildId, featuredView, accentColor, this._client.Rest);

            await this._featuredService.SetGuildFeatured(guildFeatured);

            Log.Information("GuildFeatured: Applied new featured for guild {guildId}", guild.GuildId);
        }
        catch (Exception e)
        {
            Log.Error(e, "GuildFeatured: Error applying featured for guild {guildId}", guild.GuildId);
        }
    }

    private static string BuildGuildFeaturedBio(string description)
    {
        if (description == null)
        {
            return null;
        }

        var plainText = Regex.Replace(description, @"\[([^\]]+)\]\([^)]+\)", "$1");
        var bio = $"**Server featured:**\n{plainText}";

        return bio.Length > 190 ? bio[..190] : bio;
    }

    public async Task CheckDiscordSupportersUserType()
    {
        await this._supporterService.CheckIfDiscordSupportersHaveCorrectUserType();
    }

    public async Task UpdateDiscogsUsers()
    {
        var usersToUpdate = await this._discogsService.GetOutdatedDiscogsUsers();
        await this._discogsService.UpdateDiscogsUsers(usersToUpdate);
    }

    public async Task UpdateShortcuts()
    {
        await this._shortcutService.LoadAllShortcuts();
    }

    public async Task PickNewFeatureds()
    {
        for (var i = 0; i <= 32; i++)
        {
            var dateTime = DateTime.UtcNow.AddHours(i);
            var featuredDateTime = new DateTime(dateTime.Year, dateTime.Month, dateTime.Day, dateTime.Hour, Constants.FeaturedMinute, 0);
            var hourFeatured = await this._featuredService.GetFeaturedForDateTime(featuredDateTime);

            if (hourFeatured == null)
            {
                var newFeatured = await this._featuredService.NewFeatured(featuredDateTime);

                if (newFeatured == null)
                {
                    Log.Warning("Featured: Could not pick a new one for {dateTime}", featuredDateTime);
                    return;
                }

                await this._featuredService.AddFeatured(newFeatured);
                Log.Information("Featured: Added future feature for {dateTime}", featuredDateTime);

                if (!string.IsNullOrWhiteSpace(this._botSettings.Bot.FeaturedPreviewWebhookUrl))
                {
                    await this._webhookService.SendFeaturedPreview(newFeatured, this._botSettings.Bot.FeaturedPreviewWebhookUrl);
                }
            }
        }
    }

    public void CheckIfShardsNeedReconnect()
    {
        Log.Debug("ShardReconnectTimer: Running shard reconnect timer");

        var currentProcess = Process.GetCurrentProcess();
        var uptime = DateTime.Now - currentProcess.StartTime;

        if (uptime.TotalMinutes <= 4)
        {
            Log.Information($"Skipping {nameof(CheckIfShardsNeedReconnect)} because bot only just started (uptime: {uptime.TotalMinutes:F1} minutes)");
            return;
        }

        var shards = this._client;

        foreach (var shard in shards.Where(w => w.Status == WebSocketStatus.Disconnected))
        {
            var cacheKey = $"{shard.Id}-shard-disconnected";
            if (this._cache.TryGetValue(cacheKey, out int shardDisconnected))
            {
                if (shardDisconnected >= 6 && !this._cache.TryGetValue("shard-connecting", out _))
                {
                    this._cache.Set("shard-connecting", 1, TimeSpan.FromSeconds(15));
                    Log.Information("ShardReconnectTimer: Reconnecting shard #{shardId}", shard.Id);
                    _ = shard.StartAsync();
                    this._cache.Remove(cacheKey);
                }
                else
                {
                    shardDisconnected++;
                    this._cache.Set(cacheKey, shardDisconnected, TimeSpan.FromMinutes(25 - shardDisconnected));
                    Log.Information("ShardReconnectTimer: Shard #{shardId} has been disconnected {shardDisconnected} times", shard.Id, shardDisconnected);
                }
            }
            else
            {
                Log.Information("ShardReconnectTimer: Shard #{shardId} has been disconnected one time", shard.Id);
                this._cache.Set(cacheKey, 1, TimeSpan.FromMinutes(25));
            }
        }
    }

    public async Task UpdateGlobalWhoKnowsFilters()
    {
        var filteredUsers = await this._whoKnowsFilterService.GetNewGlobalFilteredUsers();
        await this._whoKnowsFilterService.AddFilteredUsersToDatabase(filteredUsers);
    }

    public void ClearUserCache()
    {
        UpdateCacheMetrics();
        var usersBefore = Statistics.DiscordCachedUsersTotal.Value;

        foreach (var shard in this._client)
        {
            var botUserId = shard.Cache.User?.Id ?? shard.Id;

            foreach (var guild in shard.Cache.Guilds.Values)
            {
                if (guild.Users is not ConcurrentDictionary<ulong, NetCord.GuildUser> users || users.Count <= 1)
                {
                    continue;
                }

                foreach (var userId in users.Keys)
                {
                    if (userId != botUserId)
                    {
                        users.TryRemove(userId, out _);
                    }
                }
            }
        }

        UpdateCacheMetrics();
        var usersAfter = Statistics.DiscordCachedUsersTotal.Value;

        Log.Information("Purged Discord caches - Users before: {usersBefore}, after: {usersAfter}, cleared: {usersCleared}",
            usersBefore, usersAfter, usersBefore - usersAfter);
    }

    public void UpdateCacheMetrics()
    {
        try
        {
            var totalCachedUsers = 0;
            var totalCachedGuilds = 0;

            foreach (var shard in this._client)
            {
                var shardCachedUsers = 0;
                var shardCachedGuilds = shard.Cache.Guilds.Count;

                foreach (var guild in shard.Cache.Guilds.Values)
                {
                    shardCachedUsers += guild.Users.Count;
                }

                totalCachedUsers += shardCachedUsers;
                totalCachedGuilds += shardCachedGuilds;

                Statistics.DiscordCachedUsersPerShard.WithLabels(shard.Id.ToString()).Set(shardCachedUsers);
            }

            Statistics.DiscordCachedUsersTotal.Set(totalCachedUsers);
            Statistics.DiscordCachedGuildsTotal.Set(totalCachedGuilds);

            Log.Debug("Cache metrics updated - Users: {cachedUsers}, Guilds: {cachedGuilds}",
                totalCachedUsers, totalCachedGuilds);
        }
        catch (Exception e)
        {
            Log.Error(e, "Error updating cache metrics");
        }
    }

    public void ClearInternalLogs()
    {
        PublicProperties.UsedCommandsResponses = new ConcurrentDictionary<ulong, CommandResponse>();
        PublicProperties.UsedCommandsResponseMessageId = new ConcurrentDictionary<ulong, ulong>();
        PublicProperties.UsedCommandsResponseContextId = new ConcurrentDictionary<ulong, ulong>();
        PublicProperties.UsedCommandDiscordUserIds = new ConcurrentDictionary<ulong, ulong>();
        PublicProperties.UsedCommandsReferencedMusic = new ConcurrentDictionary<ulong, ReferencedMusic>();

        Log.Information("Cleared internal logs");
    }

    private static int _enrichMissingMetadataRunning;

    public async Task EnrichMissingMetadata()
    {
        if (Interlocked.CompareExchange(ref _enrichMissingMetadataRunning, 1, 0) != 0)
        {
            Log.Information($"{nameof(EnrichMissingMetadata)}: previous batch still running, skipping");
            return;
        }

        Log.Information($"Running {nameof(EnrichMissingMetadata)}");

        try
        {
            var musicDataFactory = this._serviceProvider.GetRequiredService<MusicDataFactory>();
            await musicDataFactory.EnrichMissingMetadata();
        }
        catch (Exception e)
        {
            Log.Error(e, nameof(EnrichMissingMetadata));
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _enrichMissingMetadataRunning, 0);
        }
    }

    public async Task UpdateBotLists()
    {
        await this._botListService.UpdateBotLists();
    }

    public void Dispose()
    {
        // Don't dispose _updateQueueHandler - let it continue processing
        GC.SuppressFinalize(this);
    }
}

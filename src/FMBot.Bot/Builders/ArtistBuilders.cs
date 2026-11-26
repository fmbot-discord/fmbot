using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Fergun.Interactive;
using Fergun.Interactive.Pagination;
using FMBot.AppleMusic;
using FMBot.Bot.Extensions;
using FMBot.Bot.Factories;
using FMBot.Bot.Interfaces;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Bot.Services;
using FMBot.Bot.Services.Guild;
using FMBot.Bot.Services.ThirdParty;
using FMBot.Bot.Services.WhoKnows;
using FMBot.Domain;
using FMBot.Domain.Enums;
using FMBot.Domain.Extensions;
using FMBot.Domain.Interfaces;
using FMBot.Domain.Models;
using FMBot.Images.Generators;
using FMBot.LastFM.Repositories;
using FMBot.Persistence.Domain.Models;
using Microsoft.Extensions.Caching.Memory;
using NetCord;
using NetCord.Gateway;
using DiscordGuild = NetCord.Gateway.Guild;
using NetCord.Rest;
using SkiaSharp;
using Guild = FMBot.Persistence.Domain.Models.Guild;
using StringExtensions = FMBot.Bot.Extensions.StringExtensions;

namespace FMBot.Bot.Builders;

public class ArtistBuilders
{
    private readonly ArtistsService _artistsService;
    private readonly IDataSourceFactory _dataSourceFactory;
    private readonly GuildService _guildService;
    private readonly UserService _userService;
    private readonly WhoKnowsArtistService _whoKnowsArtistService;
    private readonly WhoKnowsPlayService _whoKnowsPlayService;
    private readonly PlayService _playService;
    private readonly UpdateService _updateService;
    private readonly IndexService _indexService;
    private readonly CrownService _crownService;
    private readonly WhoKnowsService _whoKnowsService;
    private readonly SmallIndexRepository _smallIndexRepository;
    private readonly SupporterService _supporterService;
    private readonly PuppeteerService _puppeteerService;
    private readonly CountryService _countryService;
    private readonly GenreService _genreService;
    private readonly DiscogsService _discogsService;
    private readonly CensorService _censorService;
    private readonly FeaturedService _featuredService;
    private readonly MusicDataFactory _musicDataFactory;
    private readonly ShardedGatewayClient _client;
    private readonly IMemoryCache _cache;
    private readonly FriendsService _friendsService;
    private readonly GraphService _graphService;
    private readonly OpenAiService _openAiService;


    public ArtistBuilders(ArtistsService artistsService,
        IDataSourceFactory dataSourceFactory,
        GuildService guildService,
        UserService userService,
        WhoKnowsArtistService whoKnowsArtistService,
        PlayService playService,
        UpdateService updateService,
        IndexService indexService,
        WhoKnowsPlayService whoKnowsPlayService,
        CrownService crownService,
        WhoKnowsService whoKnowsService,
        SmallIndexRepository smallIndexRepository,
        SupporterService supporterService,
        PuppeteerService puppeteerService,
        CountryService countryService,
        GenreService genreService,
        DiscogsService discogsService,
        CensorService censorService,
        FeaturedService featuredService,
        MusicDataFactory musicDataFactory,
        ShardedGatewayClient client,
        IMemoryCache cache,
        FriendsService friendsService,
        GraphService graphService,
        OpenAiService openAiService)
    {
        this._artistsService = artistsService;
        this._dataSourceFactory = dataSourceFactory;
        this._guildService = guildService;
        this._userService = userService;
        this._whoKnowsArtistService = whoKnowsArtistService;
        this._playService = playService;
        this._updateService = updateService;
        this._indexService = indexService;
        this._whoKnowsPlayService = whoKnowsPlayService;
        this._crownService = crownService;
        this._whoKnowsService = whoKnowsService;
        this._smallIndexRepository = smallIndexRepository;
        this._supporterService = supporterService;
        this._puppeteerService = puppeteerService;
        this._countryService = countryService;
        this._genreService = genreService;
        this._discogsService = discogsService;
        this._censorService = censorService;
        this._featuredService = featuredService;
        this._musicDataFactory = musicDataFactory;
        this._client = client;
        this._cache = cache;
        this._friendsService = friendsService;
        this._graphService = graphService;
        this._openAiService = openAiService;
    }

    public async Task<ResponseModel> ArtistInfoAsync(ContextModel context,
        UserSettingsModel userSettings,
        string searchValue,
        bool redirectsEnabled)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        var artistSearch = await this._artistsService.SearchArtist(response, context.DiscordUser, context.Localizer, searchValue,
            context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm,
            userId: context.ContextUser.UserId, redirectsEnabled: redirectsEnabled,
            interactionId: context.InteractionId,
            referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);
        if (artistSearch.Artist == null)
        {
            artistSearch.Response.ResponseType = ResponseType.ComponentsV2;
            artistSearch.Response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            return artistSearch.Response;
        }

        var fullArtistTask = this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist, searchValue, redirectsEnabled);
        var userTitleTask = this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);
        var featuredHistoryTask = this._featuredService.GetArtistFeaturedHistory(artistSearch.Artist.ArtistName);

        Task<PlayHistorySummary> playHistoryTask = null;
        if (context.ContextUser.UserType != UserType.User && artistSearch.Artist.UserPlaycount > 0)
        {
            playHistoryTask = this._playService.GetArtistPlayHistory(context.ContextUser.UserId,
                artistSearch.Artist.ArtistName);
        }

        Task<(int week, int month)> recentPlaycountsTask = null;
        if (playHistoryTask == null && artistSearch.Artist.UserPlaycount.HasValue)
        {
            recentPlaycountsTask = this._playService.GetRecentArtistPlaycounts(context.ContextUser.UserId,
                artistSearch.Artist.ArtistName);
        }

        Guild guild = null;
        IDictionary<int, FullGuildUser> guildUsers = null;
        Task<IList<WhoKnowsObjectWithUser>> indexedUsersTask = null;
        Task<List<FeaturedLog>> guildFeaturedHistoryTask = null;
        if (context.DiscordGuild != null)
        {
            var guildTask = this._guildService.GetGuildForWhoKnows(context.DiscordGuild.Id);
            var guildUsersTask = this._guildService.GetGuildUsers(context.DiscordGuild.Id);

            guild = await guildTask;
            guildUsers = await guildUsersTask;

            if (guild != null)
            {
                guildFeaturedHistoryTask = this._featuredService.GetGuildArtistFeaturedHistory(guild,
                    artistSearch.Artist.ArtistName);
            }

            if (guild?.LastIndexed != null)
            {
                indexedUsersTask = this._whoKnowsArtistService.GetIndexedUsersForArtist(context.DiscordGuild,
                    guildUsers, artistSearch.Artist.ArtistName);
            }
        }

        var fullArtist = await fullArtistTask;

        var aiDescriptionTask = this._openAiService.GetArtistDescription(fullArtist, artistSearch.Artist);

        var userTitle = await userTitleTask;
        var featuredHistory = await featuredHistoryTask;
        var guildFeaturedHistory = guildFeaturedHistoryTask != null ? await guildFeaturedHistoryTask : null;

        var showThumbnail = false;
        Color? artistImageColor = null;
        if (fullArtist.SpotifyImageUrl != null)
        {
            var safeForChannelTask = this._censorService.IsSafeForChannel(context.DiscordGuild,
                context.DiscordChannel, fullArtist.Name);
            var accentColorTask = this._artistsService.GetArtistAccentColorAsync(
                fullArtist.SpotifyImageUrl, fullArtist.Id, fullArtist.Name);

            if (await safeForChannelTask == CensorService.CensorResult.Safe)
            {
                showThumbnail = true;
            }

            artistImageColor = await accentColorTask;
            response.ComponentsContainer.WithAccentColor(artistImageColor);
        }

        var headerSection = new StringBuilder();
        headerSection.AppendLine(artistSearch.Artist.ArtistUrl != null
            ? $"## {StringExtensions.MarkdownLink(artistSearch.Artist.ArtistName, artistSearch.Artist.ArtistUrl)}"
            : $"## {artistSearch.Artist.ArtistName}");

        var countryFlag = fullArtist.CountryCode != null
            ? this._countryService.Countries.FirstOrDefault(f => f.Code == fullArtist.CountryCode)?.Emoji
            : null;

        if (!string.IsNullOrWhiteSpace(fullArtist.Disambiguation))
        {
            if (fullArtist.Location != null)
            {
                headerSection.AppendLine(countryFlag != null
                    ? context.Localize("artist.disambiguationFromFlag", ("disambiguation", fullArtist.Disambiguation),
                        ("location", fullArtist.Location), ("flag", countryFlag))
                    : context.Localize("artist.disambiguationFrom", ("disambiguation", fullArtist.Disambiguation),
                        ("location", fullArtist.Location)));
            }
            else
            {
                headerSection.AppendLine($"**{fullArtist.Disambiguation}**");
            }
        }

        if (fullArtist.Location != null && string.IsNullOrWhiteSpace(fullArtist.Disambiguation))
        {
            headerSection.AppendLine(countryFlag != null
                ? context.Localize("artist.fromLocationFlag", ("location", fullArtist.Location), ("flag", countryFlag))
                : context.Localize("artist.fromLocation", ("location", fullArtist.Location)));
        }

        if (fullArtist.StartDate.HasValue && !fullArtist.EndDate.HasValue)
        {
            var specifiedDateTime = DateTime.SpecifyKind(fullArtist.StartDate.Value, DateTimeKind.Utc);
            var dateValue = ((DateTimeOffset)specifiedDateTime).AddHours(12).ToUnixTimeSeconds();

            if (fullArtist.Type?.ToLower() == "person")
            {
                headerSection.AppendLine(context.Localize("artist.born", ("date", $"<t:{dateValue}:D>"),
                    ("birthday", ArtistsService.IsArtistBirthday(fullArtist.StartDate))));
            }
            else
            {
                headerSection.AppendLine(context.Localize("artist.started", ("date", $"<t:{dateValue}:D>")));
            }
        }

        if (fullArtist.StartDate.HasValue && fullArtist.EndDate.HasValue)
        {
            var specifiedStartDateTime = DateTime.SpecifyKind(fullArtist.StartDate.Value, DateTimeKind.Utc);
            var startDateValue = ((DateTimeOffset)specifiedStartDateTime).AddHours(12).ToUnixTimeSeconds();
            var specifiedEndDateTime = DateTime.SpecifyKind(fullArtist.EndDate.Value, DateTimeKind.Utc);
            var endDateValue = ((DateTimeOffset)specifiedEndDateTime).AddHours(12).ToUnixTimeSeconds();

            if (fullArtist.Type?.ToLower() == "person")
            {
                headerSection.AppendLine(context.Localize("artist.born", ("date", $"<t:{startDateValue}:D>"),
                    ("birthday", ArtistsService.IsArtistBirthday(fullArtist.StartDate))));
                headerSection.AppendLine(context.Localize("artist.died", ("date", $"<t:{endDateValue}:D>")));
            }
            else
            {
                headerSection.AppendLine(context.Localize("artist.startedBirthday", ("date", $"<t:{startDateValue}:D>"),
                    ("birthday", ArtistsService.IsArtistBirthday(fullArtist.StartDate))));
                headerSection.AppendLine(context.Localize("artist.stopped", ("date", $"<t:{endDateValue}:D>")));
            }
        }

        if (fullArtist.Type != null)
        {
            headerSection.Append($"-# {fullArtist.Type}");
            if (fullArtist.Gender != null)
            {
                headerSection.Append($" - {fullArtist.Gender}");
            }
            headerSection.AppendLine();
        }

        var hasMusicBrainzInfo = !string.IsNullOrWhiteSpace(fullArtist.Disambiguation) ||
            fullArtist.Location != null || fullArtist.Type != null || fullArtist.StartDate.HasValue;

        StringBuilder userStats = null;
        MediaGalleryProperties playHistoryGraph = null;
        if (artistSearch.Artist.UserPlaycount.HasValue)
        {
            var correctPlaycountTask = this._updateService.CorrectUserArtistPlaycount(context.ContextUser.UserId,
                artistSearch.Artist.ArtistName, artistSearch.Artist.UserPlaycount.Value);

            userStats = new StringBuilder();
            var playsLine = context.LocalizeCount("artist.playsBy", artistSearch.Artist.UserPlaycount.Value,
                ("user", userTitle));

            var playHistory = playHistoryTask != null ? await playHistoryTask : null;
            var monthPlays = playHistory?.MonthPlays ??
                             (recentPlaycountsTask != null ? (await recentPlaycountsTask).month : 0);

            if (monthPlays > 0)
            {
                playsLine = context.LocalizeCount("artist.playsByLastMonth",
                    artistSearch.Artist.UserPlaycount.Value, ("user", userTitle),
                    ("lastMonth", monthPlays.Format(context.NumberFormat)));
            }

            userStats.AppendLine(playsLine);

            if (playHistory != null)
            {
                var firstPlay = playHistory.FirstPlay;
                if (firstPlay != null)
                {
                    var firstListenValue = ((DateTimeOffset)firstPlay).ToUnixTimeSeconds();
                    var lastPlay = playHistory.LastPlay;

                    if (lastPlay != null && lastPlay.Value.Date > firstPlay.Value.Date)
                    {
                        var lastListenValue = ((DateTimeOffset)lastPlay).ToUnixTimeSeconds();
                        userStats.AppendLine(context.Localize("artist.discoveredLastDate",
                            ("discovered", $"<t:{firstListenValue}:D>"), ("last", $"<t:{lastListenValue}:D>")));
                    }
                    else
                    {
                        userStats.AppendLine(context.Localize("artist.discoveredDate",
                            ("date", $"<t:{firstListenValue}:D>")));
                    }
                }

                playHistoryGraph = await this._graphService.BuildPlayHistoryGraph(context, response,
                    playHistory.DailyPlays, "artist-plays.png", imageColor: artistImageColor);
            }
            else
            {
                var randomHintNumber = new Random().Next(0, Constants.SupporterPromoChance);
                if (randomHintNumber == 1 &&
                    this._supporterService.ShowSupporterPromotionalMessage(context.ContextUser.UserType,
                        context.DiscordGuild?.Id))
                {
                    this._supporterService.SetGuildSupporterPromoCache(context.DiscordGuild?.Id);
                    userStats.AppendLine(context.Localize("artist.supporterDiscoveryDates",
                        ("url", Constants.GetSupporterDiscordLink)));
                }
            }

            if (context.ContextUser.TotalPlaycount is > 0 && artistSearch.Artist.UserPlaycount is >= 30)
            {
                userStats.AppendLine(context.Localize("artist.percentOfAllPlays",
                    ("percentage", ((decimal)artistSearch.Artist.UserPlaycount.Value / context.ContextUser.TotalPlaycount.Value).FormatPercentage(context.NumberFormat))));
            }

            await correctPlaycountTask;
        }

        var userStatsInHeader = !hasMusicBrainzInfo && showThumbnail && userStats != null;
        if (userStatsInHeader)
        {
            headerSection.AppendLine();
            headerSection.Append(userStats.ToString().TrimEnd());
        }

        if (showThumbnail)
        {
            response.ComponentsContainer.WithSection([
                new TextDisplayProperties(headerSection.ToString().TrimEnd())
            ], fullArtist.SpotifyImageUrl);
        }
        else
        {
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(headerSection.ToString().TrimEnd()));
        }

        if (userStatsInHeader && playHistoryGraph != null)
        {
            response.ComponentsContainer.AddComponent(playHistoryGraph);
        }

        var artistDescription = await aiDescriptionTask;
        if (!string.IsNullOrWhiteSpace(artistDescription))
        {
            response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(artistDescription));
        }

        var statsSection = new StringBuilder();

        if (context.DiscordGuild != null)
        {
            if (indexedUsersTask != null)
            {
                var usersWithArtist = await indexedUsersTask;
                var (_, filteredUsersWithArtist) =
                    WhoKnowsService.FilterWhoKnowsObjects(usersWithArtist, guildUsers, guild,
                        context.ContextUser.UserId);

                if (filteredUsersWithArtist.Count != 0)
                {
                    var serverListeners = filteredUsersWithArtist.Count;
                    var serverPlaycount = filteredUsersWithArtist.Sum(a => a.Playcount);

                    statsSection.AppendLine(context.LocalizeCount("artist.serverPlaysListeners", serverPlaycount,
                        ("listeners", context.LocalizeCount("artist.listenersBold", serverListeners))));
                }
            }

            var guildAlsoPlaying = this._whoKnowsPlayService.GuildAlsoPlayingArtist(context.Localizer, context.ContextUser.UserId,
                guildUsers, guild, artistSearch.Artist.ArtistName);

            if (guildAlsoPlaying != null)
            {
                statsSection.AppendLine(guildAlsoPlaying);
            }
        }

        statsSection.AppendLine(context.LocalizeCount("artist.lastfmPlaysListeners",
            artistSearch.Artist.TotalPlaycount,
            ("listeners", context.LocalizeCount("artist.listenersBold", artistSearch.Artist.TotalListeners))));

        if (featuredHistory.Any() || guildFeaturedHistory is { Count: > 0 })
        {
            statsSection.AppendLine(FeaturedService.GetFeaturedTimesString(featuredHistory.Count, guildFeaturedHistory?.Count ?? 0));
        }

        if (artistSearch.IsRandom)
        {
            statsSection.AppendLine(
                context.LocalizeCount("artist.randomPosition",
                    artistSearch.RandomArtistPlaycount.GetValueOrDefault(),
                    ("position", artistSearch.RandomArtistPosition.Format(context.NumberFormat))));
        }

        response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
        response.ComponentsContainer.AddComponent(new TextDisplayProperties(statsSection.ToString().TrimEnd()));

        if (userStats != null && !userStatsInHeader)
        {
            response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(userStats.ToString().TrimEnd()));

            if (playHistoryGraph != null)
            {
                response.ComponentsContainer.AddComponent(playHistoryGraph);
            }
        }

        if (fullArtist.ArtistGenres != null && fullArtist.ArtistGenres.Any())
        {
            response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(
                $"-# {GenreService.GenresToString(fullArtist.ArtistGenres.ToList())}"));
        }

        var viewingUserId = userSettings.DiscordUserId;
        var navRow = new ActionRowProperties();
        navRow.AddComponents(
            new ButtonProperties(
                $"{InteractionConstants.Artist.Overview}:{fullArtist.Id}:{viewingUserId}:{context.ContextUser.DiscordUserId}",
                context.Localize("shared.overview"), EmojiProperties.Standard("\ud83d\udcca"),
                ButtonStyle.Secondary),
            new ButtonProperties(
                $"{InteractionConstants.Artist.Tracks}:{fullArtist.Id}:{viewingUserId}:{context.ContextUser.DiscordUserId}:",
                EmojiProperties.Standard("\ud83c\udfb6"), ButtonStyle.Secondary),
            new ButtonProperties(
                $"{InteractionConstants.Artist.Albums}:{fullArtist.Id}:{viewingUserId}:{context.ContextUser.DiscordUserId}:",
                EmojiProperties.Standard("\ud83d\udcbd"), ButtonStyle.Secondary));
        response.ComponentsContainer.WithActionRow(navRow);

        var socialRow = new ActionRowProperties();

        if (context.ContextUser.RymEnabled == true && fullArtist.ArtistLinks != null &&
            fullArtist.ArtistLinks.Any(a => a.Type == LinkType.RateYourMusic))
        {
            var rym = fullArtist.ArtistLinks.First(f => f.Type == LinkType.RateYourMusic);
            socialRow.AddComponents(
                new LinkButtonProperties(rym.Url, EmojiProperties.Custom(DiscordConstants.RateYourMusic)));
        }
        else if (fullArtist.SpotifyId != null)
        {
            socialRow.AddComponents(new LinkButtonProperties(
                $"https://open.spotify.com/artist/{fullArtist.SpotifyId}",
                EmojiProperties.Custom(DiscordConstants.Spotify)));

            if (fullArtist.AppleMusicUrl != null)
            {
                socialRow.AddComponents(new LinkButtonProperties(fullArtist.AppleMusicUrl,
                    EmojiProperties.Custom(DiscordConstants.AppleMusic)));
            }
        }

        if (fullArtist.ArtistLinks != null && fullArtist.ArtistLinks.Any())
        {
            var instagram = fullArtist.ArtistLinks.FirstOrDefault(f => f.Type == LinkType.Instagram);
            if (instagram != null && socialRow.Components.Count() < 5)
            {
                socialRow.AddComponents(new LinkButtonProperties(instagram.Url,
                    EmojiProperties.Custom(DiscordConstants.Instagram)));
            }

            var twitter = fullArtist.ArtistLinks.FirstOrDefault(f => f.Type == LinkType.Twitter);
            if (twitter != null && socialRow.Components.Count() < 5)
            {
                socialRow.AddComponents(new LinkButtonProperties(twitter.Url,
                    EmojiProperties.Custom(DiscordConstants.Twitter)));
            }

            var tiktok = fullArtist.ArtistLinks.FirstOrDefault(f => f.Type == LinkType.TikTok);
            if (tiktok != null && socialRow.Components.Count() < 5)
            {
                socialRow.AddComponents(new LinkButtonProperties(tiktok.Url,
                    EmojiProperties.Custom(DiscordConstants.TikTok)));
            }

            var bandcamp = fullArtist.ArtistLinks.FirstOrDefault(f => f.Type == LinkType.Bandcamp);
            if (bandcamp != null && socialRow.Components.Count() < 5)
            {
                socialRow.AddComponents(new LinkButtonProperties(bandcamp.Url,
                    EmojiProperties.Custom(DiscordConstants.Bandcamp)));
            }
        }

        if (socialRow.Components.Any())
        {
            response.ComponentsContainer.WithActionRow(socialRow);
        }

        return response;
    }

    public async Task<ResponseModel> ArtistOverviewAsync(ContextModel context,
        UserSettingsModel userSettings,
        string searchValue,
        bool redirectsEnabled)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        var artistSearch = await this._artistsService.SearchArtist(response, context.DiscordUser, context.Localizer, searchValue,
            context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm,
            userId: context.ContextUser.UserId,
            otherUserUsername: userSettings.UserNameLastFm, redirectsEnabled: redirectsEnabled,
            interactionId: context.InteractionId,
            referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);
        if (artistSearch.Artist == null)
        {
            artistSearch.Response.ResponseType = ResponseType.ComponentsV2;
            artistSearch.Response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            return artistSearch.Response;
        }

        var fullArtistTask = this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist, searchValue, redirectsEnabled);

        var user = context.ContextUser;
        string overviewHeader;

        if (userSettings.DifferentUser)
        {
            var titleTask = this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);
            var discogsTask = this._userService.GetUserWithDiscogs(userSettings.DiscordUserId);

            overviewHeader = context.Localize("artist.overview.headerOther",
                ("user", userSettings.DisplayName),
                ("requester", await titleTask));
            user = await discogsTask;
        }
        else
        {
            overviewHeader = context.Localize("artist.overview.headerSelf",
                ("user", await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser)));
        }

        Task<DateTime?> firstPlayTask = null;
        if (user.UserType != UserType.User && artistSearch.Artist.UserPlaycount > 0)
        {
            firstPlayTask = this._playService.GetArtistFirstPlayDate(user.UserId, artistSearch.Artist.ArtistName);
        }

        Task<(int week, int month)> recentPlaycountsTask = null;
        if (artistSearch.Artist.UserPlaycount > 0)
        {
            recentPlaycountsTask = this._playService.GetRecentArtistPlaycounts(userSettings.UserId,
                artistSearch.Artist.ArtistName);
        }

        var fullArtist = await fullArtistTask;

        var showThumbnail = false;
        if (fullArtist.SpotifyImageUrl != null)
        {
            var safeForChannelTask = this._censorService.IsSafeForChannel(context.DiscordGuild,
                context.DiscordChannel, fullArtist.Name);
            var accentColorTask = this._artistsService.GetArtistAccentColorAsync(
                fullArtist.SpotifyImageUrl, fullArtist.Id, fullArtist.Name);

            if (await safeForChannelTask == CensorService.CensorResult.Safe)
            {
                showThumbnail = true;
            }

            response.ComponentsContainer.WithAccentColor(await accentColorTask);
        }

        var headerSection = new StringBuilder();
        headerSection.AppendLine(artistSearch.Artist.ArtistUrl != null
            ? $"## {StringExtensions.MarkdownLink(artistSearch.Artist.ArtistName, artistSearch.Artist.ArtistUrl)}"
            : $"## {artistSearch.Artist.ArtistName}");
        headerSection.AppendLine(overviewHeader);

        if (artistSearch.Artist.UserPlaycount > 0)
        {
            var monthPlaycount = 0;
            if (recentPlaycountsTask != null)
            {
                var recentPlaycounts = await recentPlaycountsTask;
                monthPlaycount = recentPlaycounts.month;
            }

            headerSection.AppendLine(monthPlaycount > 0
                ? context.LocalizeCount("artist.overview.playsLastMonth",
                    artistSearch.Artist.UserPlaycount.GetValueOrDefault(),
                    ("lastMonth", monthPlaycount.Format(context.NumberFormat)))
                : context.LocalizeCount("artist.overview.plays",
                    artistSearch.Artist.UserPlaycount.GetValueOrDefault()));

            if (firstPlayTask != null)
            {
                var firstPlay = await firstPlayTask;
                if (firstPlay != null)
                {
                    var firstListenValue = ((DateTimeOffset)firstPlay).ToUnixTimeSeconds();
                    headerSection.AppendLine(context.Localize("artist.discoveredDate",
                        ("date", $"<t:{firstListenValue}:D>")));
                }
            }
            else
            {
                var randomHintNumber = new Random().Next(0, Constants.SupporterPromoChance);
                if (randomHintNumber == 1 &&
                    this._supporterService.ShowSupporterPromotionalMessage(context.ContextUser.UserType,
                        context.DiscordGuild?.Id))
                {
                    this._supporterService.SetGuildSupporterPromoCache(context.DiscordGuild?.Id);
                    headerSection.AppendLine(context.Localize("artist.supporterDiscoveryDates",
                        ("url", Constants.GetSupporterOverviewLink)));
                }
            }
        }
        else
        {
            headerSection.AppendLine(context.Localize("artist.overview.noPlays"));
        }

        if (showThumbnail)
        {
            response.ComponentsContainer.WithSection([
                new TextDisplayProperties(headerSection.ToString().TrimEnd())
            ], fullArtist.SpotifyImageUrl);
        }
        else
        {
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(headerSection.ToString().TrimEnd()));
        }

        var artistTracksButton = false;
        var artistAlbumsButton = false;
        if (artistSearch.Artist.UserPlaycount > 0)
        {
            var topTracks =
                await this._artistsService.GetTopTracksForArtist(userSettings.UserId, artistSearch.Artist.ArtistName);

            if (topTracks.Any())
            {
                var topTracksDescription = new StringBuilder();
                artistTracksButton = true;
                topTracksDescription.AppendLine(userSettings.DifferentUser
                    ? context.Localize("artist.overview.topTracksOther")
                    : context.Localize("artist.overview.topTracksSelf"));

                var counter = 1;
                foreach (var track in topTracks.Take(8))
                {
                    topTracksDescription.AppendLine(
                        $"`{counter}`  **{StringExtensions.Sanitize(StringExtensions.TruncateLongString(track.Name, 40))}** - " +
                        $"*{track.Playcount.Format(context.NumberFormat)}x*");
                    counter++;
                }

                response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
                response.ComponentsContainer.AddComponent(new TextDisplayProperties(topTracksDescription.ToString().TrimEnd()));
            }

            var topAlbums =
                await this._artistsService.GetUserAlbumsForArtist(userSettings.UserId, artistSearch.Artist.ArtistName);
            if (topAlbums.Any())
            {
                var topAlbumsDescription = new StringBuilder();
                artistAlbumsButton = true;
                topAlbumsDescription.AppendLine(userSettings.DifferentUser
                    ? context.Localize("artist.overview.topAlbumsOther")
                    : context.Localize("artist.overview.topAlbumsSelf"));

                var counter = 1;
                foreach (var album in topAlbums.Take(8))
                {
                    topAlbumsDescription.AppendLine(
                        $"`{counter}`  **{StringExtensions.Sanitize(StringExtensions.TruncateLongString(album.Name, 40))}** - " +
                        $"*{album.Playcount.Format(context.NumberFormat)}x*");
                    counter++;
                }

                response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
                response.ComponentsContainer.AddComponent(new TextDisplayProperties(topAlbumsDescription.ToString().TrimEnd()));
            }
        }

        if (user.UserDiscogs != null && user.DiscogsReleases.Any())
        {
            var artistCollection = user.DiscogsReleases
                .Where(w => w.Release.Artist.StartsWith(artistSearch.Artist.ArtistName,
                                StringComparison.OrdinalIgnoreCase) ||
                            artistSearch.Artist.ArtistName.StartsWith(w.Release.Artist,
                                StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (artistCollection.Any())
            {
                var discogsText = new StringBuilder();
                foreach (var album in artistCollection.Take(4))
                {
                    discogsText.Append(StringService.UserDiscogsWithAlbumName(album));
                }

                if (artistCollection.Count > 4)
                {
                    discogsText.Append(context.LocalizeCount("artist.overview.discogsMore", artistCollection.Count - 4));
                }

                response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
                response.ComponentsContainer.AddComponent(new TextDisplayProperties(discogsText.ToString().TrimEnd()));
            }
        }

        if (fullArtist.ArtistGenres != null && fullArtist.ArtistGenres.Any())
        {
            response.ComponentsContainer.AddComponent(new ComponentSeparatorProperties());
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(
                $"-# {GenreService.GenresToString(fullArtist.ArtistGenres.ToList())}"));
        }

        var actionRow = new ActionRowProperties()
            .WithButton(context.Localize("artist.overview.buttons.artist"),
                $"{InteractionConstants.Artist.Info}:{fullArtist.Id}:{userSettings.DiscordUserId}:{context.ContextUser.DiscordUserId}",
                style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.Info))
            .WithButton(context.Localize("artist.overview.buttons.allTracks"),
                $"{InteractionConstants.Artist.Tracks}:{fullArtist.Id}:{userSettings.DiscordUserId}:{context.ContextUser.DiscordUserId}:",
                style: ButtonStyle.Secondary, disabled: !artistTracksButton, emote: EmojiProperties.Standard("\ud83c\udfb6"))
            .WithButton(context.Localize("artist.overview.buttons.allAlbums"),
                $"{InteractionConstants.Artist.Albums}:{fullArtist.Id}:{userSettings.DiscordUserId}:{context.ContextUser.DiscordUserId}:",
                style: ButtonStyle.Secondary, disabled: !artistAlbumsButton, emote: EmojiProperties.Standard("\ud83d\udcbd"));
        response.ComponentsContainer.WithActionRow(actionRow);

        return response;
    }

    private static async Task<(ArtistSearch ArtistSearch, ResponseModel Response, bool PeriodIsName)>
        SearchArtistWithPeriod(Func<ResponseModel, string, Task<ArtistSearch>> searchArtist, ResponseModel response,
            string searchValue, string searchValueWithoutPeriod)
    {
        var artistSearch = await searchArtist(response, searchValue);
        if (searchValueWithoutPeriod == null)
        {
            return (artistSearch, response, false);
        }

        var periodResponse = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };
        var periodSearch = await searchArtist(periodResponse, searchValueWithoutPeriod);

        if (artistSearch.Artist != null &&
            SettingService.NameContainsPeriodWords(searchValue, searchValueWithoutPeriod,
                artistSearch.Artist.ArtistName) &&
            !SettingService.PeriodMatchIsBetter(artistSearch.Artist, periodSearch.Artist))
        {
            return (artistSearch, response, true);
        }

        return (periodSearch, periodResponse, false);
    }

    public async Task<ResponseModel> ArtistTracksAsync(ContextModel context,
        TimeSettingsModel timeSettings,
        UserSettingsModel userSettings,
        string searchValue,
        bool redirectsEnabled,
        string searchValueWithoutPeriod = null)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        Task<ArtistSearch> SearchArtist(ResponseModel searchResponse, string artistValues) =>
            this._artistsService.SearchArtist(searchResponse, context.DiscordUser, context.Localizer, artistValues,
                context.ContextUser.UserNameLastFM,
                context.ContextUser.SessionKeyLastFm, userSettings.UserNameLastFm, true, userSettings.UserId,
                redirectsEnabled: redirectsEnabled, interactionId: context.InteractionId,
                referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);

        (var artistSearch, response, var periodIsName) =
            await SearchArtistWithPeriod(SearchArtist, response, searchValue, searchValueWithoutPeriod);
        if (periodIsName)
        {
            timeSettings = null;
        }

        if (artistSearch.Artist == null)
        {
            artistSearch.Response.ResponseType = ResponseType.ComponentsV2;
            artistSearch.Response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            return artistSearch.Response;
        }

        string periodNote = null;
        if (timeSettings != null)
        {
            if (PlayService.PeriodRequiresSupporter(context.ContextUser.UserType, timeSettings))
            {
                periodNote = context.Localize("artist.tracks.periodSupporterPromo",
                    ("url", Constants.GetSupporterOverviewLink));
            }
            else if (PlayService.PeriodRequiresSupporter(userSettings.UserType, timeSettings))
            {
                periodNote = context.Localize("artist.tracks.periodOtherNotSupporter",
                    ("user", StringExtensions.Sanitize(userSettings.DisplayName)));
            }
            else if (await this._playService.GetPeriodNotStoredSince(userSettings, timeSettings) is { } notStoredSince)
            {
                periodNote = context.Localize("artist.tracks.periodNotStored",
                    ("user", StringExtensions.Sanitize(userSettings.DisplayName)),
                    ("date", $"<t:{((DateTimeOffset)notStoredSince).ToUnixTimeSeconds()}:D>"));
            }

            if (periodNote != null)
            {
                timeSettings = null;
            }
        }

        var dbArtist =
            await this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist, redirectsEnabled: redirectsEnabled);

        if (artistSearch.Artist.UserPlaycount.HasValue && !userSettings.DifferentUser)
        {
            await this._updateService.CorrectUserArtistPlaycount(userSettings.UserId, artistSearch.Artist.ArtistName,
                artistSearch.Artist.UserPlaycount.Value);
        }

        var topTracks = timeSettings != null
            ? await this._playService.GetUserTopTracksForArtist(userSettings.UserId, artistSearch.Artist.ArtistName,
                timeSettings.StartDateTime, timeSettings.EndDateTime)
            : await this._artistsService.GetTopTracksForArtist(userSettings.UserId, artistSearch.Artist.ArtistName);

        if (topTracks.Count == 0 &&
            timeSettings == null &&
            artistSearch.Artist.UserPlaycount >= 15 &&
            !userSettings.DifferentUser)
        {
            var user = await this._userService.GetUserForIdAsync(userSettings.UserId);
            await this._indexService.ModularUpdate(user, UpdateType.Tracks);
            topTracks = await this._artistsService.GetTopTracksForArtist(userSettings.UserId,
                artistSearch.Artist.ArtistName);
        }

        var maybeMissingResults = !SupporterService.IsSupporter(userSettings.UserType) &&
                                  !userSettings.DifferentUser &&
                                  timeSettings == null &&
                                  (await this._artistsService.GetUserTrackCount(userSettings.UserId)) >= 6000 &&
                                  topTracks.Sum(s => s.Playcount) < artistSearch.Artist.UserPlaycount;

        var userTitle = await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);

        if (topTracks.Count == 0)
        {
            var noTracksUser =
                $"{StringExtensions.Sanitize(userSettings.DisplayName)}{userSettings.UserType.UserTypeToIcon()}";
            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            response.ComponentsContainer.WithTextDisplay(timeSettings != null
                ? context.Localize("artist.tracks.noTracksInPeriod", ("user", noTracksUser),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)),
                    ("period", context.Localizer.AltPeriodLabel(timeSettings)))
                : context.Localize("artist.tracks.noTracks", ("user", noTracksUser),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName))));

            if (periodNote != null)
            {
                response.ComponentsContainer.WithTextDisplay(periodNote);
            }

            var noResultsRow = new ActionRowProperties()
                .WithButton(context.Localize("shared.overview"),
                    $"{InteractionConstants.Artist.Overview}:{dbArtist.Id}:{userSettings.DiscordUserId}:{context.ContextUser.DiscordUserId}",
                    style: ButtonStyle.Secondary, emote: EmojiProperties.Standard("\ud83d\udcca"));
            response.ComponentsContainer.WithActionRow(noResultsRow);

            response.CommandResponse = CommandResponse.NoScrobbles;
            return response;
        }

        string title;
        if (timeSettings != null)
        {
            var period = context.Localizer.AltPeriodLabel(timeSettings);
            title = userSettings.DifferentUser
                ? context.Localize("artist.tracks.titleOtherInPeriod",
                    ("user", StringExtensions.Sanitize(userSettings.DisplayName)),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)), ("period", period))
                : context.Localize("artist.tracks.titleSelfInPeriod",
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)), ("period", period));
        }
        else
        {
            title = userSettings.DifferentUser
                ? context.Localize("artist.tracks.titleOther", ("user", StringExtensions.Sanitize(userSettings.DisplayName)),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)))
                : context.Localize("artist.tracks.titleSelf", ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)));
        }

        var footer = new StringBuilder();

        if (artistSearch.IsRandom)
        {
            footer.AppendLine(
                context.LocalizeCount("artist.randomPosition",
                    artistSearch.RandomArtistPlaycount.GetValueOrDefault(),
                    ("position", artistSearch.RandomArtistPosition.Format(context.NumberFormat))));
        }

        footer.Append(context.LocalizeCount("artist.tracks.differentTracks", topTracks.Count));

        if (userSettings.DifferentUser)
        {
            footer.AppendLine();
            footer.Append(context.LocalizeCount("artist.totalArtistPlays",
                artistSearch.Artist.UserPlaycount.GetValueOrDefault(), ("user", userSettings.UserNameLastFm)));
            footer.AppendLine();
            footer.Append(context.Localize("shared.requestedBy", ("user", userTitle)));
        }
        else
        {
            footer.AppendLine();
            footer.Append(context.LocalizeCount("artist.totalArtistPlays",
                artistSearch.Artist.UserPlaycount.GetValueOrDefault(), ("user", userTitle)));
        }

        if (maybeMissingResults)
        {
            footer.AppendLine();
            footer.Append(context.Localize("artist.tracks.missingResults"));
        }

        var footerText = footer.ToString().TrimEnd();

        var pageDescriptions = new List<string>();
        var topTrackPages = topTracks.ChunkBy(10);
        var counter = 1;

        foreach (var topTrackPage in topTrackPages)
        {
            var pageString = new StringBuilder();
            foreach (var track in topTrackPage)
            {
                pageString.AppendLine(
                    $"{counter}. **{StringExtensions.Sanitize(track.Name)}** - *{context.LocalizeCount("shared.plays", track.Playcount)}*");
                counter++;
            }

            pageDescriptions.Add(pageString.ToString().TrimEnd());
        }

        var overviewId =
            $"{InteractionConstants.Artist.Overview}:{dbArtist.Id}:{userSettings.DiscordUserId}:{context.ContextUser.DiscordUserId}";
        var footerLines = footerText.Replace("\n", "\n-# ");
        if (periodNote != null)
        {
            footerLines += $"\n{periodNote}";
        }

        if (pageDescriptions.Count == 1)
        {
            response.ResponseType = ResponseType.ComponentsV2;

            response.ComponentsContainer.WithTextDisplay(title);
            response.ComponentsContainer.WithSeparator();
            response.ComponentsContainer.WithTextDisplay(pageDescriptions[0]);
            response.ComponentsContainer.WithSeparator();
            response.ComponentsContainer.WithTextDisplay($"-# {footerLines}");

            var actionRow = new ActionRowProperties()
                .WithButton(context.Localize("shared.overview"), overviewId,
                    style: ButtonStyle.Secondary, emote: EmojiProperties.Standard("\ud83d\udcca"));
            response.ComponentsContainer.WithActionRow(actionRow);
        }
        else
        {
            response.ResponseType = ResponseType.Paginator;

            var paginator = new ComponentPaginatorBuilder()
                .WithPageFactory(GeneratePage)
                .WithPageCount(Math.Max(1, pageDescriptions.Count))
                .WithActionOnTimeout(ActionOnStop.DisableInput);

            response.ComponentPaginator = paginator;

            IPage GeneratePage(IComponentPaginator p)
            {
                var container = new ComponentContainerProperties();

                container.WithTextDisplay(title);
                container.WithSeparator();

                var currentPage = pageDescriptions.ElementAtOrDefault(p.CurrentPageIndex);
                if (currentPage != null)
                {
                    container.WithTextDisplay(currentPage);
                }

                container.WithSeparator();
                container.WithTextDisplay($"-# {context.Localize("shared.pageCounter", ("page", (p.CurrentPageIndex + 1).ToString()), ("pages", pageDescriptions.Count.ToString()))} — {footerLines}");

                if (pageDescriptions.Count > 1)
                {
                    var paginationRow = new ActionRowProperties()
                        .AddFirstButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesFirst))
                        .AddPreviousButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesPrevious))
                        .AddNextButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesNext))
                        .AddLastButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesLast))
                        .WithButton(null, overviewId, style: ButtonStyle.Secondary, emote: EmojiProperties.Standard("\ud83d\udcca"));
                    container.WithActionRow(paginationRow);
                }

                return new PageBuilder()
                    .WithAllowedMentions(AllowedMentionsProperties.None)
                    .WithMessageFlags(MessageFlags.IsComponentsV2)
                    .WithComponents([container])
                    .Build();
            }
        }

        return response;
    }

    public async Task<ResponseModel> ArtistAlbumsAsync(ContextModel context,
        UserSettingsModel userSettings,
        string searchValue,
        bool redirectsEnabled,
        bool hideSingles = false,
        TimeSettingsModel timeSettings = null,
        string searchValueWithoutPeriod = null)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        Task<ArtistSearch> SearchArtist(ResponseModel searchResponse, string artistValues) =>
            this._artistsService.SearchArtist(searchResponse, context.DiscordUser, context.Localizer, artistValues,
                context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm, userSettings.UserNameLastFm,
                true, userSettings.UserId, redirectsEnabled: redirectsEnabled, interactionId: context.InteractionId,
                referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);

        (var artistSearch, response, var periodIsName) =
            await SearchArtistWithPeriod(SearchArtist, response, searchValue, searchValueWithoutPeriod);
        if (periodIsName)
        {
            timeSettings = null;
        }

        if (artistSearch.Artist == null)
        {
            artistSearch.Response.ResponseType = ResponseType.ComponentsV2;
            artistSearch.Response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            return artistSearch.Response;
        }

        string periodNote = null;
        if (timeSettings != null)
        {
            if (PlayService.PeriodRequiresSupporter(context.ContextUser.UserType, timeSettings))
            {
                periodNote = context.Localize("artist.albums.periodSupporterPromo",
                    ("url", Constants.GetSupporterOverviewLink));
            }
            else if (PlayService.PeriodRequiresSupporter(userSettings.UserType, timeSettings))
            {
                periodNote = context.Localize("artist.albums.periodOtherNotSupporter",
                    ("user", StringExtensions.Sanitize(userSettings.DisplayName)));
            }
            else if (await this._playService.GetPeriodNotStoredSince(userSettings, timeSettings) is { } notStoredSince)
            {
                periodNote = context.Localize("artist.albums.periodNotStored",
                    ("user", StringExtensions.Sanitize(userSettings.DisplayName)),
                    ("date", $"<t:{((DateTimeOffset)notStoredSince).ToUnixTimeSeconds()}:D>"));
            }

            if (periodNote != null)
            {
                timeSettings = null;
            }
        }

        var dbArtist =
            await this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist, redirectsEnabled: redirectsEnabled);

        if (artistSearch.Artist.UserPlaycount.HasValue && !userSettings.DifferentUser)
        {
            await this._updateService.CorrectUserArtistPlaycount(userSettings.UserId, artistSearch.Artist.ArtistName,
                artistSearch.Artist.UserPlaycount.Value);
        }

        var topAlbums = timeSettings != null
            ? await this._playService.GetUserTopAlbumsForArtist(userSettings.UserId, artistSearch.Artist.ArtistName,
                timeSettings.StartDateTime, timeSettings.EndDateTime)
            : await this._artistsService.GetUserAlbumsForArtist(userSettings.UserId, artistSearch.Artist.ArtistName);
        var userTitle = await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);

        if (topAlbums.Count == 0 &&
            timeSettings == null &&
            artistSearch.Artist.UserPlaycount >= 15 &&
            !userSettings.DifferentUser)
        {
            var user = await this._userService.GetUserForIdAsync(userSettings.UserId);
            await this._indexService.ModularUpdate(user, UpdateType.Albums);
            topAlbums = await this._artistsService.GetUserAlbumsForArtist(userSettings.UserId,
                artistSearch.Artist.ArtistName);
        }

        if (topAlbums.Count == 0)
        {
            var noAlbumsUser =
                $"{StringExtensions.Sanitize(userSettings.DisplayName)}{userSettings.UserType.UserTypeToIcon()}";
            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            response.ComponentsContainer.WithTextDisplay(timeSettings != null
                ? context.Localize("artist.albums.noAlbumsInPeriod", ("user", noAlbumsUser),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)),
                    ("period", context.Localizer.AltPeriodLabel(timeSettings)))
                : context.Localize("artist.albums.noAlbums", ("user", noAlbumsUser)));

            if (periodNote != null)
            {
                response.ComponentsContainer.WithTextDisplay(periodNote);
            }

            response.CommandResponse = CommandResponse.NoScrobbles;
            return response;
        }

        if (hideSingles)
        {
            topAlbums = await this._artistsService.FilterSinglesFromUserAlbums(topAlbums);

            if (topAlbums.Count == 0)
            {
                response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
                response.ComponentsContainer.WithTextDisplay(context.Localize("artist.albums.noAlbumsAfterSingles",
                    ("user", $"{StringExtensions.Sanitize(userSettings.DisplayName)}{userSettings.UserType.UserTypeToIcon()}")));
                response.CommandResponse = CommandResponse.NoScrobbles;
                return response;
            }
        }

        var maybeMissingResults = !SupporterService.IsSupporter(userSettings.UserType) &&
                                  !userSettings.DifferentUser &&
                                  timeSettings == null &&
                                  (await this._artistsService.GetUserAlbumCount(userSettings.UserId)) >= 5000 &&
                                  topAlbums.Sum(s => s.Playcount) < artistSearch.Artist.UserPlaycount;

        string title;
        if (timeSettings != null)
        {
            var period = context.Localizer.AltPeriodLabel(timeSettings);
            title = userSettings.DifferentUser
                ? context.Localize("artist.albums.titleOtherInPeriod",
                    ("user", StringExtensions.Sanitize(userSettings.DisplayName)),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)), ("period", period))
                : context.Localize("artist.albums.titleSelfInPeriod",
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)), ("period", period));
        }
        else
        {
            title = userSettings.DifferentUser
                ? context.Localize("artist.albums.titleOther", ("user", StringExtensions.Sanitize(userSettings.DisplayName)),
                    ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)))
                : context.Localize("artist.albums.titleSelf", ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)));
        }

        var footer = new StringBuilder();

        if (maybeMissingResults)
        {
            footer.AppendLine(context.Localize("artist.albums.missingResults"));
        }

        if (hideSingles)
        {
            footer.AppendLine(context.Localize("artist.albums.filteringSingles"));
        }

        if (userSettings.DifferentUser)
        {
            footer.Append(context.LocalizeCount("artist.totalArtistPlays",
                artistSearch.Artist.UserPlaycount.GetValueOrDefault(), ("user", userSettings.UserNameLastFm)));
            footer.AppendLine();
            footer.Append(context.Localize("shared.requestedBy", ("user", userTitle)));
        }
        else
        {
            footer.Append(context.LocalizeCount("artist.totalArtistPlays",
                artistSearch.Artist.UserPlaycount.GetValueOrDefault(), ("user", userTitle)));
        }

        var footerText = footer.ToString().TrimEnd();

        var pageDescriptions = new List<string>();
        var albumPages = topAlbums.ChunkBy(10);
        var counter = 1;

        foreach (var albumPage in albumPages)
        {
            var pageString = new StringBuilder();
            foreach (var artistAlbum in albumPage)
            {
                pageString.AppendLine(
                    $"{counter}. **{artistAlbum.Name}** - *{context.LocalizeCount("shared.plays", artistAlbum.Playcount)}*");
                counter++;
            }

            pageDescriptions.Add(pageString.ToString().TrimEnd());
        }

        var overviewId =
            $"{InteractionConstants.Artist.Overview}:{dbArtist.Id}:{userSettings.DiscordUserId}:{context.ContextUser.DiscordUserId}";
        var footerLines = footerText.Replace("\n", "\n-# ");
        if (periodNote != null)
        {
            footerLines += $"\n{periodNote}";
        }

        if (pageDescriptions.Count == 1)
        {
            response.ResponseType = ResponseType.ComponentsV2;

            response.ComponentsContainer.WithTextDisplay(title);
            response.ComponentsContainer.WithSeparator();
            response.ComponentsContainer.WithTextDisplay(pageDescriptions[0]);
            response.ComponentsContainer.WithSeparator();
            response.ComponentsContainer.WithTextDisplay($"-# {footerLines}");

            var actionRow = new ActionRowProperties()
                .WithButton(context.Localize("shared.overview"), overviewId,
                    style: ButtonStyle.Secondary, emote: EmojiProperties.Standard("\ud83d\udcca"));
            response.ComponentsContainer.WithActionRow(actionRow);
        }
        else
        {
            response.ResponseType = ResponseType.Paginator;

            var paginator = new ComponentPaginatorBuilder()
                .WithPageFactory(GeneratePage)
                .WithPageCount(Math.Max(1, pageDescriptions.Count))
                .WithActionOnTimeout(ActionOnStop.DisableInput);

            response.ComponentPaginator = paginator;

            IPage GeneratePage(IComponentPaginator p)
            {
                var container = new ComponentContainerProperties();

                container.WithTextDisplay(title);
                container.WithSeparator();

                var currentPage = pageDescriptions.ElementAtOrDefault(p.CurrentPageIndex);
                if (currentPage != null)
                {
                    container.WithTextDisplay(currentPage);
                }

                container.WithSeparator();
                container.WithTextDisplay($"-# Page {p.CurrentPageIndex + 1}/{pageDescriptions.Count} — {footerLines}");

                if (pageDescriptions.Count > 1)
                {
                    var paginationRow = new ActionRowProperties()
                        .AddFirstButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesFirst))
                        .AddPreviousButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesPrevious))
                        .AddNextButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesNext))
                        .AddLastButton(p, style: ButtonStyle.Secondary, emote: EmojiProperties.Custom(DiscordConstants.PagesLast))
                        .WithButton(null, overviewId, style: ButtonStyle.Secondary, emote: EmojiProperties.Standard("\ud83d\udcca"));
                    container.WithActionRow(paginationRow);
                }

                return new PageBuilder()
                    .WithAllowedMentions(AllowedMentionsProperties.None)
                    .WithMessageFlags(MessageFlags.IsComponentsV2)
                    .WithComponents([container])
                    .Build();
            }
        }

        return response;
    }

    public async Task<ResponseModel> GuildArtistsAsync(
        ContextModel context,
        Guild guild,
        GuildRankingSettings guildListSettings,
        List<ulong> roles = null)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Embed,
        };

        int[] roleUserIds = null;
        if (roles != null && roles.Any())
        {
            var guildUsers = await this._guildService.GetGuildUsers(context.DiscordGuild.Id);
            roleUserIds = guildUsers.Values
                .Where(w => w.Roles != null && w.Roles.Any(roles.Contains))
                .Select(s => s.UserId)
                .ToArray();
        }

        ICollection<GuildArtist> topGuildArtists;
        IList<GuildArtist> previousTopGuildArtists = null;
        if (guildListSettings.ChartTimePeriod == TimePeriod.AllTime)
        {
            topGuildArtists =
                await this._whoKnowsArtistService.GetTopAllTimeArtistsForGuild(guild.GuildId,
                    guildListSettings.OrderType, userIds: roleUserIds);
        }
        else
        {
            topGuildArtists = await this._playService.GetGuildTopArtistsPlays(guild.GuildId,
                guildListSettings.StartDateTime, guildListSettings.OrderType, guildListSettings.EndDateTime,
                userIds: roleUserIds);
            previousTopGuildArtists = (await this._playService.GetGuildTopArtistsPlays(guild.GuildId,
                guildListSettings.BillboardStartDateTime, guildListSettings.OrderType, guildListSettings.BillboardEndDateTime,
                userIds: roleUserIds)).ToList();
        }

        var title = context.Localize("artist.server.title",
            ("period", context.Localizer.PeriodLabel(guildListSettings)),
            ("server", context.DiscordGuild.Name));

        var footerLabel = guildListSettings.OrderType == OrderType.Listeners
            ? context.Localize("server.orderListeners")
            : context.Localize("server.orderPlays");

        string footerHint = new Random().Next(0, 5) switch
        {
            1 => context.Localize("server.hintWhoKnowsArtist", ("command", $"{context.Prefix}whoknows")),
            2 => context.Localize("server.hintTimePeriods"),
            3 => context.Localize("server.hintSorting"),
            _ => null
        };

        var artistPages = topGuildArtists.Chunk(12).ToList();

        var counter = 1;
        var pageDescriptions = new List<string>();
        foreach (var page in artistPages)
        {
            var pageString = new StringBuilder();
            foreach (var track in page)
            {
                var name = guildListSettings.OrderType == OrderType.Listeners
                    ? $"`{track.ListenerCount.Format(context.NumberFormat)}` · **{StringExtensions.Sanitize(track.ArtistName)}** · *{context.LocalizeCount("shared.plays", track.TotalPlaycount)}*"
                    : $"`{track.TotalPlaycount.Format(context.NumberFormat)}` · **{StringExtensions.Sanitize(track.ArtistName)}** · *{context.LocalizeCount("shared.listeners", track.ListenerCount)}*";

                if (previousTopGuildArtists != null && previousTopGuildArtists.Any())
                {
                    var previousTopArtist =
                        previousTopGuildArtists.FirstOrDefault(f => f.ArtistName == track.ArtistName);
                    int? previousPosition = previousTopArtist == null
                        ? null
                        : previousTopGuildArtists.IndexOf(previousTopArtist);

                    pageString.AppendLine(StringService.GetBillboardLine(name, counter - 1, previousPosition, false)
                        .Text);
                }
                else
                {
                    pageString.AppendLine(name);
                }

                counter++;
            }

            pageDescriptions.Add(pageString.ToString());
        }

        if (pageDescriptions.Count == 0)
        {
            pageDescriptions.Add(roles != null && roles.Any()
                ? context.Localize("artist.server.noResultsRoles")
                : context.Localize("artist.server.noResults"));
        }

        RoleMenuProperties roleMenu = null;
        if (guildListSettings.DisplayRoleFilter &&
            PublicProperties.PremiumServers.ContainsKey(context.DiscordGuild.Id))
        {
            roleMenu = new RoleMenuProperties(
                    $"{InteractionConstants.ServerArtistsRolePicker}:{(int)guildListSettings.OrderType}:{guildListSettings.TimeDescription}")
                .WithPlaceholder(context.Localize("shared.roleFilterPlaceholder"))
                .WithMinValues(0)
                .WithMaxValues(25);
        }

        var pageFooters = new List<string>();
        for (var i = 0; i < pageDescriptions.Count; i++)
        {
            var pageFooter = $"-# {footerLabel} - {context.Localize("shared.pageCounter", ("page", (i + 1).ToString()), ("pages", pageDescriptions.Count.ToString()))}";
            if (roles != null && roles.Any())
            {
                pageFooter += $"\n-# {context.LocalizeCount("shared.roleFilterEnabled", roles.Count)}";
            }
            if (footerHint != null)
            {
                pageFooter += $"\n-# {footerHint}";
            }

            pageFooters.Add(pageFooter);
        }

        response.ComponentPaginator =
            StringService.BuildContainerPaginator($"### {title}", pageDescriptions, pageFooters, menu: roleMenu);
        response.ResponseType = ResponseType.Paginator;
        return response;
    }

    public async Task<ResponseModel> TopArtistsAsync(
        ContextModel context,
        TopListSettings topListSettings,
        TimeSettingsModel timeSettings,
        UserSettingsModel userSettings,
        ResponseMode mode)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Paginator,
        };

        var requesterTitle = await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);

        var userTitle = !userSettings.DifferentUser
            ? requesterTitle
            : context.Localize("shared.requestedByTitle",
                ("user", userSettings.UserNameLastFm),
                ("requester", requesterTitle));

        var userUrl = LastfmUrlExtensions.GetUserUrl(userSettings.UserNameLastFm,
            $"/library/artists?{timeSettings.UrlParameter}");

        var artists = await this._dataSourceFactory.GetTopArtistsAsync(userSettings.UserNameLastFm,
            timeSettings, topListSettings.ListAmount, 1, true);

        if (!artists.Success || artists.Content == null)
        {
            response.ComponentsContainer.ErrorResponse(artists.Error, artists.Message, "top artists", context.Localizer, context.DiscordUser);
            response.CommandResponse = CommandResponse.LastFmError;
            response.ResponseType = ResponseType.ComponentsV2;
            response.WithLastFmErrorGraph(artists.Error);
            return response;
        }

        if (artists.Content.TopArtists == null || !artists.Content.TopArtists.Any())
        {
            response.ComponentsContainer.WithTextDisplay(context.Localize("artist.top.noResults", ("url", userUrl)));
            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            response.CommandResponse = CommandResponse.NoScrobbles;
            response.ResponseType = ResponseType.ComponentsV2;
            return response;
        }

        if (timeSettings.TimePeriod == TimePeriod.AllTime && !userSettings.DifferentUser)
        {
            _ = Task.Run(() =>
                this._smallIndexRepository.UpdateUserArtists(context.ContextUser, artists.Content.TopArtists));
        }

        if (mode == ResponseMode.Image)
        {
            var totalPlays = await this._dataSourceFactory.GetScrobbleCountFromDateAsync(userSettings.UserNameLastFm,
                timeSettings.TimeFrom,
                userSettings.SessionKeyLastFm, timeSettings.TimeUntil);
            await this._artistsService.FillArtistImages(artists.Content.TopArtists);

            var firstArtistImage =
                artists.Content.TopArtists.FirstOrDefault(f => f.ArtistImageUrl != null)?.ArtistImageUrl;

            using var image = await this._puppeteerService.GetTopList(userTitle, context.Localize("artist.topArtistsImageTitle"), "artists",
                timeSettings.Description,
                artists.Content.TotalAmount.GetValueOrDefault(), totalPlays.GetValueOrDefault(), firstArtistImage,
                artists.TopList, context.NumberFormat);

            var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            response.Stream = encoded.AsStream(true);
            response.FileName = $"top-artists-{userSettings.UserId}.png";
            response.ResponseType = ResponseType.ImageOnly;

            return response;
        }

        var previousTopArtists = new List<TopArtist>();
        if (topListSettings.Billboard && timeSettings.BillboardStartDateTime.HasValue &&
            timeSettings.BillboardEndDateTime.HasValue)
        {
            var previousArtistsCall = await this._dataSourceFactory
                .GetTopArtistsForCustomTimePeriodAsync(userSettings.UserNameLastFm,
                    timeSettings.BillboardStartDateTime.Value, timeSettings.BillboardEndDateTime.Value, 200);

            if (previousArtistsCall.Success)
            {
                previousTopArtists.AddRange(previousArtistsCall.Content.TopArtists);
            }
        }

        var titleUser = !userSettings.DifferentUser
            ? await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser, userUrl)
            : context.Localize("shared.requestedByTitle",
                ("user", StringExtensions.MarkdownLink(userSettings.UserNameLastFm, userUrl)),
                ("requester", StringExtensions.Sanitize(requesterTitle)));
        var title = context.Localize("artist.top.title",
            ("period", context.Localizer.PeriodLabel(timeSettings)), ("user", titleUser));

        var importDescription = new StringBuilder();
        ImportService.AddImportDescription(importDescription, artists.PlaySources);

        var artistPages = artists.Content.TopArtists.ChunkBy((int)topListSettings.EmbedSize);

        var counter = 1;
        var pageCounter = 1;
        var rnd = new Random().Next(0, 4);
        var pageDescriptions = new List<string>();
        var pageFooters = new List<string>();

        foreach (var artistPage in artistPages)
        {
            var artistPageString = new StringBuilder();
            foreach (var artist in artistPage)
            {
                var name =
                    $"**{StringExtensions.MarkdownLink(artist.ArtistName, artist.ArtistUrl)}** - *{context.LocalizeCount("shared.plays", artist.UserPlaycount)}*";

                if (topListSettings.Billboard && previousTopArtists.Any())
                {
                    var previousTopArtist = previousTopArtists.FirstOrDefault(f => f.ArtistName == artist.ArtistName);
                    int? previousPosition =
                        previousTopArtist == null ? null : previousTopArtists.IndexOf(previousTopArtist);

                    artistPageString.AppendLine(
                        StringService.GetBillboardLine(name, counter - 1, previousPosition).Text);
                }
                else
                {
                    artistPageString.Append($"{counter}. ");
                    artistPageString.AppendLine(name);
                }

                counter++;
            }

            var footer = new StringBuilder();

            if (importDescription.Length > 0)
            {
                footer.AppendLine($"-# {importDescription.ToString().TrimEnd()}");
            }

            if (artists.Content.TotalAmount.HasValue)
            {
                footer.AppendLine($"-# {context.LocalizeCount("artist.top.pageCounterArtists",
                    artists.Content.TotalAmount.Value,
                    ("page", pageCounter.ToString()), ("pages", artistPages.Count.ToString()))}");
            }
            else
            {
                footer.AppendLine($"-# {context.Localize("shared.pageCounter", ("page", pageCounter.ToString()),
                    ("pages", artistPages.Count.ToString()))}");
            }

            if (topListSettings.Billboard)
            {
                footer.AppendLine($"-# {StringService.GetBillBoardSettingString(timeSettings, userSettings.RegisteredLastFm)}");
            }

            if (rnd == 1 && !topListSettings.Billboard && context.SelectMenu == null)
            {
                footer.AppendLine($"-# {context.Localize("shared.billboardHint")}");
            }

            pageDescriptions.Add(artistPageString.ToString());
            pageFooters.Add(footer.ToString());
            pageCounter++;
        }

        response.ComponentPaginator =
            StringService.BuildContainerPaginator($"### {title}", pageDescriptions, pageFooters,
                DiscordConstants.LastFmColorRed, context.SelectMenu);
        response.ResponseType = ResponseType.Paginator;
        return response;
    }

    public static ResponseModel DiscoverySupporterRequired(ContextModel context, UserSettingsModel userSettings,
        string source = "discoveries")
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2
        };

        if (context.ContextUser.UserType == UserType.User)
        {
            var description = source switch
            {
                "discoverydate" => context.Localize("artist.discoveryDateSupporterRequired"),
                "lastlistened" => context.Localize("artist.lastListenedSupporterRequired"),
                _ => context.Localize("artist.discoveriesSupporterRequired")
            };

            response.ComponentsContainer.WithAccentColor(DiscordConstants.InformationColorBlue);
            response.ComponentsContainer.AddComponent(new TextDisplayProperties(description));

            response.ComponentsContainer.WithSeparator();
            response.ComponentsContainer.AddComponent(new ActionRowProperties()
                .AddComponents(new ButtonProperties(
                    InteractionConstants.SupporterLinks.GeneratePurchaseButtons(source: source),
                    context.Localize("buttons.getFmbotSupporter"), ButtonStyle.Primary)));

            response.CommandResponse = CommandResponse.SupporterRequired;

            return response;
        }

        if (userSettings.UserType == UserType.User)
        {
            response.ComponentsContainer.WithAccentColor(DiscordConstants.InformationColorBlue);
            response.ComponentsContainer.AddComponent(
                new TextDisplayProperties(context.Localize("artist.discoveriesOtherSupporterOnly")));

            response.ComponentsContainer.WithSeparator();
            response.ComponentsContainer.AddComponent(new ActionRowProperties()
                .AddComponents(new ButtonProperties(
                    InteractionConstants.SupporterLinks.GeneratePurchaseButtons(source: source),
                    ".fmbot supporter", ButtonStyle.Secondary)));

            response.CommandResponse = CommandResponse.SupporterRequired;

            return response;
        }

        return null;
    }

    public async Task<ResponseModel> ArtistDiscoveriesAsync(
        ContextModel context,
        TopListSettings topListSettings,
        TimeSettingsModel timeSettings,
        UserSettingsModel userSettings,
        ResponseMode mode)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Paginator,
        };

        var requesterTitle = await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);

        var userTitle = !userSettings.DifferentUser
            ? requesterTitle
            : $"{userSettings.UserNameLastFm}, requested by {requesterTitle}";

        if (context.ContextUser.LastUpdated < DateTime.UtcNow.AddHours(-1))
        {
            await this._updateService.UpdateUser(context.ContextUser);
        }

        var userUrl = LastfmUrlExtensions.GetUserUrl(userSettings.UserNameLastFm,
            $"/library/artists?{timeSettings.UrlParameter}");

        var allPlays = await this._playService.GetAllUserPlays(userSettings.UserId);

        var knownArtists = allPlays
            .Where(w => w.TimePlayed < timeSettings.StartDateTime)
            .GroupBy(g => g.ArtistName, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.Key)
            .ToHashSet();

        var allArtists = allPlays
            .GroupBy(g => g.ArtistName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(d => d.Key, d => d.Count(), StringComparer.OrdinalIgnoreCase);

        var topNewArtists = allPlays
            .Where(w => w.TimePlayed >= timeSettings.StartDateTime && w.TimePlayed <= timeSettings.EndDateTime)
            .GroupBy(g => g.ArtistName, StringComparer.OrdinalIgnoreCase)
            .Select(s => new TopArtist
            {
                ArtistName = s.Key,
                UserPlaycount = allArtists[s.Key],
                FirstPlay = s.OrderBy(o => o.TimePlayed).First().TimePlayed,
                ArtistUrl = LastfmUrlExtensions.GetArtistUrl(s.Key)
            })
            .Where(w => !knownArtists.Any(a => a.Equals(w.ArtistName, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(o => o.UserPlaycount)
            .ToList();

        if (mode == ResponseMode.Image && topNewArtists.Any())
        {
            var topList = topNewArtists.Select(s => new TopListObject
            {
                Name = s.ArtistName,
                SubName = $"{s.FirstPlay.Value:MMM d yyyy}",
                Playcount = s.UserPlaycount
            }).ToList();

            var totalPlays = allPlays.Count(w =>
                w.TimePlayed >= timeSettings.StartDateTime && w.TimePlayed <= timeSettings.EndDateTime);
            var backgroundImage = (await this._artistsService.GetArtistFromDatabase(topNewArtists.First().ArtistName))
                ?.SpotifyImageUrl;

            using var image = await this._puppeteerService.GetTopList(userTitle, "Newly discovered artists", "new artists",
                timeSettings.Description,
                topNewArtists.Count, totalPlays, backgroundImage, topList, context.NumberFormat);

            var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            response.Stream = encoded.AsStream(true);
            response.FileName = $"top-tracks-{userSettings.UserId}.png";
            response.ResponseType = ResponseType.ImageOnly;

            return response;
        }

        var titleUser = !userSettings.DifferentUser
            ? await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser, userUrl)
            : $"{StringExtensions.MarkdownLink(userSettings.UserNameLastFm, userUrl)}, requested by {StringExtensions.Sanitize(requesterTitle)}";
        var title = $"Discovered artists in {timeSettings.AltDescription.ToLower()} for {titleUser}";

        var artistPages = topNewArtists.ChunkBy((int)topListSettings.EmbedSize);

        var counter = 1;
        var pageCounter = 1;
        var pageDescriptions = new List<string>();
        var pageFooters = new List<string>();

        foreach (var artistPage in artistPages)
        {
            var artistPageString = new StringBuilder();
            for (var index = 0; index < artistPage.Count; index++)
            {
                var newArtist = artistPage.ToList()[index];

                artistPageString.Append($"{counter}. ");
                artistPageString.AppendLine(
                    $"**{StringExtensions.MarkdownLink(StringExtensions.TruncateLongString(newArtist.ArtistName, 28), LastfmUrlExtensions.GetArtistUrl(newArtist.ArtistName))}** " +
                    $"— *{context.LocalizeCount("shared.plays", newArtist.UserPlaycount)}* " +
                    $"— on **<t:{newArtist.FirstPlay.Value.ToUnixEpochDate()}:D>**");

                counter++;
            }

            pageDescriptions.Add(artistPageString.ToString());
            pageFooters.Add($"-# {context.LocalizeCount("artist.discoveries.pageCounter", topNewArtists.Count,
                ("page", pageCounter.ToString()), ("pages", artistPages.Count.ToString()))}");
            pageCounter++;
        }

        if (pageDescriptions.Count == 0)
        {
            pageDescriptions.Add($"No discovered artists in {timeSettings.Description}.");
            pageFooters.Add(null);
        }

        response.ComponentPaginator =
            StringService.BuildContainerPaginator($"### {title}", pageDescriptions, pageFooters,
                DiscordConstants.LastFmColorRed, context.SelectMenu);
        response.ResponseType = ResponseType.Paginator;
        return response;
    }

    public async Task<ResponseModel> ArtistPlaysAsync(ContextModel context,
        UserSettingsModel userSettings,
        string artistName,
        bool redirectsEnabled,
        TimeSettingsModel timeSettings = null,
        string artistNameWithoutPeriod = null)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        Task<ArtistSearch> SearchArtist(ResponseModel searchResponse, string searchValue) =>
            this._artistsService.SearchArtist(searchResponse, context.DiscordUser, context.Localizer, searchValue,
                context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm, userSettings.UserNameLastFm,
                userId: context.ContextUser.UserId, redirectsEnabled: redirectsEnabled,
                interactionId: context.InteractionId,
                referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);

        (var artistSearch, response, var periodIsName) =
            await SearchArtistWithPeriod(SearchArtist, response, artistName, artistNameWithoutPeriod);
        if (periodIsName)
        {
            timeSettings = null;
        }

        if (artistSearch.Artist == null)
        {
            artistSearch.Response.ResponseType = ResponseType.ComponentsV2;
            artistSearch.Response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            return artistSearch.Response;
        }

        var periodNote = await this._playService.GetPlaysPeriodUnavailableNote(context, userSettings, timeSettings);
        if (periodNote != null)
        {
            timeSettings = null;
        }

        var showGraph = context.ContextUser.UserType != UserType.User && userSettings.UserType != UserType.User;

        Task<PlayHistorySummary> playHistoryTask = null;
        if ((showGraph || timeSettings != null) && artistSearch.Artist.UserPlaycount > 0)
        {
            playHistoryTask = this._playService.GetArtistPlayHistory(userSettings.UserId,
                artistSearch.Artist.ArtistName, timeSettings?.StartDateTime, timeSettings?.EndDateTime);
        }

        Task<PlayHistorySummary> ownPlayHistoryTask = null;
        if (showGraph && playHistoryTask != null && userSettings.DifferentUser &&
            userSettings.UserId != context.ContextUser.UserId && context.GraphType != GraphType.Off)
        {
            ownPlayHistoryTask = this._playService.GetArtistPlayHistory(context.ContextUser.UserId,
                artistSearch.Artist.ArtistName, timeSettings?.StartDateTime, timeSettings?.EndDateTime);
        }

        var userTitle = $"{StringExtensions.Sanitize(userSettings.DisplayName)}{userSettings.UserType.UserTypeToIcon()}";

        if (userSettings.DifferentUser)
        {
            await this._updateService.UpdateUser(new UpdateUserQueueItem(userSettings.UserId));
        }

        var playHistory = playHistoryTask != null ? await playHistoryTask : null;

        string reply;
        if (timeSettings != null)
        {
            var periodPlays = playHistory?.DailyPlays.Sum(s => s.Plays) ?? 0;
            reply = context.LocalizeCount("artist.plays.userPlaysInPeriod",
                periodPlays,
                ("user", userTitle),
                ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)),
                ("period", context.Localizer.AltPeriodLabel(timeSettings)));

            reply += $"\n{PlayService.GetPeriodPlaysFooter(context, timeSettings, periodPlays,
                artistSearch.Artist.UserPlaycount.GetValueOrDefault())}";
        }
        else
        {
            reply = context.LocalizeCount("artist.plays.userPlays",
                artistSearch.Artist.UserPlaycount.GetValueOrDefault(),
                ("user", userTitle),
                ("artist", StringExtensions.Sanitize(artistSearch.Artist.ArtistName)));

            (int week, int month) recentArtistPlaycounts = playHistory != null
                ? (playHistory.WeekPlays, playHistory.MonthPlays)
                : await this._playService.GetRecentArtistPlaycounts(userSettings.UserId, artistSearch.Artist.ArtistName);

            if (recentArtistPlaycounts.month != 0)
            {
                reply += $"\n{context.Localize("shared.recentWeekMonthPlays",
                    ("week", context.LocalizeCount("shared.plays", recentArtistPlaycounts.week)),
                    ("month", context.LocalizeCount("shared.plays", recentArtistPlaycounts.month)))}";
            }
        }

        if (periodNote != null)
        {
            reply += $"\n{periodNote}";
        }

        var playHistoryGraph = showGraph && playHistory != null
            ? await this._graphService.BuildPlayHistoryGraph(context, response, playHistory.DailyPlays,
                "artist-plays.png", height: GraphExtensions.CompactGraphHeight,
                windowFrom: timeSettings?.StartDateTime, windowUntil: timeSettings?.EndDateTime,
                windowTimeZone: userSettings.TimeZone,
                ownDailyPlays: ownPlayHistoryTask != null ? (await ownPlayHistoryTask).DailyPlays : null,
                displayName: userSettings.DisplayName)
            : null;

        response.TopLevelComponents.Add(new TextDisplayProperties(reply));
        if (playHistoryGraph != null)
        {
            response.TopLevelComponents.Add(playHistoryGraph);
        }

        return response;
    }

    public async Task<ResponseModel> ArtistPaceAsync(ContextModel context,
        UserSettingsModel userSettings,
        TimeSettingsModel timeSettings,
        string amount,
        string artistName, bool redirectsEnabled)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Text,
        };

        var goalAmount = SettingService.GetGoalAmount(amount, 0);

        if (artistName == null && amount != null)
        {
            artistName = amount
                .Replace(goalAmount.ToString(), "")
                .Replace($"{(int)Math.Floor((double)(goalAmount / 1000))}k", "")
                .TrimEnd()
                .TrimStart();
        }

        var artistSearch = await this._artistsService.SearchArtist(response, context.DiscordUser, context.Localizer, artistName,
            context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm, userSettings.UserNameLastFm,
            userId: context.ContextUser.UserId, redirectsEnabled: redirectsEnabled,
            interactionId: context.InteractionId,
            referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);
        if (artistSearch.Artist == null)
        {
            return artistSearch.Response;
        }

        goalAmount = SettingService.GetGoalAmount(amount, artistSearch.Artist.UserPlaycount.GetValueOrDefault(0));

        var regularPlayCount = await this._dataSourceFactory.GetScrobbleCountFromDateAsync(userSettings.UserNameLastFm,
            timeSettings.TimeFrom, userSettings.SessionKeyLastFm);

        if (regularPlayCount is null or 0)
        {
            response.Text =
                $"<@{context.DiscordUser.Id}> No plays found in the {timeSettings.Description} time period.";
            response.CommandResponse = CommandResponse.NoScrobbles;
            return response;
        }

        var artistPlayCount =
            await this._playService.GetArtistPlaycountForTimePeriodAsync(userSettings.UserId,
                artistSearch.Artist.ArtistName,
                timeSettings.PlayDays.GetValueOrDefault(30));

        if (artistPlayCount is 0)
        {
            response.Text =
                $"<@{context.DiscordUser.Id}> No plays found on **{artistSearch.Artist.ArtistName}** in the last {timeSettings.PlayDays} days.";
            response.CommandResponse = CommandResponse.NoScrobbles;
            return response;
        }

        var age = DateTimeOffset.FromUnixTimeSeconds(timeSettings.TimeFrom.GetValueOrDefault());
        var totalDays = (DateTime.UtcNow - age).TotalDays;

        var playsLeft = goalAmount - artistSearch.Artist.UserPlaycount.GetValueOrDefault(0);

        var avgPerDay = artistPlayCount / totalDays;
        var daysToAdd = playsLeft / avgPerDay;

        var limitDate = new DateTime(9999, 12, 31);

        var timeLeft = limitDate - DateTime.Today;
        var daysUntilLimit = timeLeft.Days;

        var reply = new StringBuilder();

        var determiner = "your";
        if (userSettings.DifferentUser)
        {
            reply.Append(
                $"<@{context.DiscordUser.Id}> My estimate is that the user '{StringExtensions.Sanitize(userSettings.UserNameLastFm)}'");
            determiner = "their";
        }
        else
        {
            reply.Append($"<@{context.DiscordUser.Id}> My estimate is that you");
        }

        string goalDateString;
        if (daysUntilLimit <= daysToAdd)
        {
            goalDateString = $"on a date beyond the year 9999! 🚀";
        }
        else
        {
            var goalDate = DateTime.UtcNow.AddDays(daysToAdd);
            goalDateString = $"on **<t:{goalDate.ToUnixEpochDate()}:D>**.";
        }

        reply.AppendLine(
            $" will reach **{goalAmount.Format(context.NumberFormat)}** plays on **{StringExtensions.Sanitize(artistSearch.Artist.ArtistName)}** {goalDateString}");

        reply.AppendLine(
            $"-# *Based on {determiner} average of {Math.Round(avgPerDay, 2).Format(context.NumberFormat)} plays per day in the last {Math.Round(totalDays, 0).Format(context.NumberFormat)} days — " +
            $"{artistPlayCount.Format(context.NumberFormat)} plays in this time period — {artistSearch.Artist.UserPlaycount.Format(context.NumberFormat)} alltime*");

        response.Text = reply.ToString();
        return response;
    }

    public async Task<ResponseModel> WhoKnowsArtistAsync(ContextModel context,
        WhoKnowsResponseMode mode,
        string artistValues,
        bool displayRoleSelector = false,
        List<ulong> roles = null,
        bool redirectsEnabled = true,
        bool showCrownButton = false,
        bool filterDisabled = false)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Embed,
        };

        var artistSearch = await this._artistsService.SearchArtist(response, context.DiscordUser, context.Localizer, artistValues,
            context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm, useCachedArtists: true,
            userId: context.ContextUser.UserId, redirectsEnabled: redirectsEnabled,
            interactionId: context.InteractionId,
            referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);
        if (artistSearch.Artist == null)
        {
            return artistSearch.Response;
        }

        var cachedArtistTask = this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist,
            artistSearch.Artist.ArtistName, redirectsEnabled).ObserveFaults();

        var whoKnowsContextTask = this._whoKnowsArtistService.GetFilteredUsersForArtist(context.DiscordGuild,
            context.ContextUser, artistSearch.Artist.ArtistName, artistSearch.Artist.UserPlaycount, roles,
            filterDisabled).ObserveFaults();

        var cachedArtist = await cachedArtistTask;

        var safeForChannel =
            await this._censorService.IsSafeForChannel(context.DiscordGuild, context.DiscordChannel, cachedArtist.Name);
        var imgUrl = cachedArtist.SpotifyImageUrl;

        if (safeForChannel == CensorService.CensorResult.NotSafe)
        {
            imgUrl = null;
        }

        var whoKnowsContext = await whoKnowsContextTask;
        if (whoKnowsContext == null)
        {
            return WhoKnowsService.IndexRequiredResponse(context, response);
        }

        CrownModel crownModel = null;
        if (whoKnowsContext.Guild.CrownsDisabled != true && whoKnowsContext.FilteredUsersWithArtist.Count >= 1 &&
            !displayRoleSelector && redirectsEnabled && !filterDisabled)
        {
            crownModel =
                await this._crownService.GetAndUpdateCrownForArtist(whoKnowsContext.FilteredUsersWithArtist,
                    whoKnowsContext.GuildUsers, whoKnowsContext.Guild, artistSearch.Artist.ArtistName);
            if (crownModel?.Stolen == true)
            {
                showCrownButton = true;
            }
        }

        if (showCrownButton)
        {
            var stolen = crownModel?.Stolen == true;
            response.Components = new ActionRowProperties()
                .WithButton(context.Localize("shared.crownHistory"),
                    $"{InteractionConstants.Artist.Crown}:{cachedArtist.Id}:{stolen}",
                    style: ButtonStyle.Secondary, emote: EmojiProperties.Standard("👑"));
        }

        if (mode == WhoKnowsResponseMode.Image)
        {
            using var image = await this._puppeteerService.GetWhoKnows("WhoKnows",
                context.Localize("shared.whoknows.imageInServer", ("server", context.DiscordGuild.Name)),
                imgUrl, artistSearch.Artist.ArtistName,
                whoKnowsContext.FilteredUsersWithArtist, context.ContextUser.UserId, PrivacyLevel.Server,
                context.NumberFormat,
                crownModel?.Crown,
                crownModel?.CrownHtmlResult);

            var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            response.Stream = encoded.AsStream(true);
            response.FileName = $"whoknows-{artistSearch.Artist.ArtistName}.png";
            response.ResponseType = ResponseType.ImageOnly;

            if (safeForChannel == CensorService.CensorResult.Nsfw)
            {
                response.Spoiler = true;
                response.Embed.WithTitle(context.Localize("artist.whoknows.nsfwReveal"));
                response.ResponseType = ResponseType.ImageWithEmbed;
            }
            else
            {
                response.Embed = null;
            }

            return response;
        }

        var title = context.Localize("artist.whoknows.title",
            ("artist", $"{artistSearch.Artist.ArtistName}{ArtistsService.IsArtistBirthday(cachedArtist?.StartDate)}"),
            ("guild", context.DiscordGuild.Name));

        var footer = new StringBuilder();
        if (artistSearch.IsRandom)
        {
            footer.AppendLine(
                context.LocalizeCount("artist.randomPosition",
                    artistSearch.RandomArtistPlaycount.GetValueOrDefault(),
                    ("position", artistSearch.RandomArtistPosition.Format(context.NumberFormat))));
        }

        if (cachedArtist?.ArtistGenres != null && cachedArtist.ArtistGenres.Any())
        {
            footer.AppendLine($"{GenreService.GenresToString(cachedArtist.ArtistGenres.ToList())}");
        }

        var rnd = new Random();
        var lastIndex = await this._guildService.GetGuildIndexTimestampAsync(context.DiscordGuild);
        if (rnd.Next(0, 10) == 1 && lastIndex < DateTime.UtcNow.AddDays(-180))
        {
            footer.AppendLine(context.Localize("shared.whoknows.missingMembers",
                ("command", $"{context.Prefix}refreshmembers")));
        }

        var filterDescription = whoKnowsContext.FilterStats.GetFullDescription(context.Localizer);
        if (filterDescription != null)
        {
            footer.AppendLine(filterDescription);
        }

        if (filterDisabled)
        {
            footer.AppendLine(context.Localize("artist.whoknows.filtersDisabled"));
        }

        if (whoKnowsContext.FilteredUsersWithArtist.Any() && whoKnowsContext.FilteredUsersWithArtist.Count > 1)
        {
            var serverListeners = whoKnowsContext.FilteredUsersWithArtist.DistinctBy(d => d.UserId).Count(c => c.Playcount > 0);
            var serverPlaycount = whoKnowsContext.FilteredUsersWithArtist.DistinctBy(d => d.UserId).Sum(a => a.Playcount);
            var avgServerPlaycount = whoKnowsContext.FilteredUsersWithArtist.DistinctBy(d => d.UserId).Average(a => a.Playcount);

            footer.AppendLine(context.Localize("artist.whoknows.serverStats",
                ("listeners", context.LocalizeCount("shared.listeners", serverListeners)),
                ("plays", context.LocalizeCount("shared.plays", serverPlaycount)),
                ("avg", ((int)avgServerPlaycount).Format(context.NumberFormat))));
        }

        var guildAlsoPlaying = this._whoKnowsPlayService.GuildAlsoPlayingArtist(context.Localizer, context.ContextUser.UserId,
            whoKnowsContext.GuildUsers, whoKnowsContext.Guild, artistSearch.Artist.ArtistName);

        if (guildAlsoPlaying != null)
        {
            footer.AppendLine(guildAlsoPlaying);
        }

        if (artistSearch.LatestScrobble is { NowPlaying: false, TimePlayed: not null } &&
            artistSearch.LatestScrobble.TimePlayed < DateTime.UtcNow.AddHours(-2))
        {
            footer.AppendLine(context.Localize("shared.outOfSyncHint",
                ("command", $"{context.Prefix}outofsync")));
        }

        var closeFriendUserIds = await this._friendsService.GetCloseFriendUserIdsAsync(context.ContextUser);

        if (mode == WhoKnowsResponseMode.Pagination)
        {
            var paginator = WhoKnowsService.CreateWhoKnowsPaginator(whoKnowsContext.FilteredUsersWithArtist,
                context.ContextUser.UserId, PrivacyLevel.Server, context.Localizer,
                title, footer.ToString(), crownModel, closeFriendUserIds: closeFriendUserIds);

            response.ResponseType = ResponseType.Paginator;
            response.ComponentPaginator = paginator;
            return response;
        }

        var serverUsers = WhoKnowsService.WhoKnowsListToString(whoKnowsContext.FilteredUsersWithArtist,
            context.ContextUser.UserId,
            PrivacyLevel.Server, context.Localizer, crownModel, closeFriendUserIds: closeFriendUserIds);
        if (whoKnowsContext.FilteredUsersWithArtist.Count == 0)
        {
            serverUsers = context.Localize("artist.whoknows.nobodyInServer");
        }

        response.Embed.WithDescription(serverUsers);

        response.Embed.WithTitle(title);

        if (artistSearch.Artist.ArtistUrl != null &&
            Uri.IsWellFormedUriString(artistSearch.Artist.ArtistUrl, UriKind.Absolute))
        {
            response.Embed.WithUrl(artistSearch.Artist.ArtistUrl);
        }

        response.EmbedFooter.WithText(footer.ToString());
        response.Embed.WithFooter(response.EmbedFooter);

        if (imgUrl != null && safeForChannel == CensorService.CensorResult.Safe)
        {
            response.Embed.WithThumbnail(imgUrl);

            var accentColor = await this._artistsService.GetArtistAccentColorAsync(
                imgUrl, cachedArtist.Id, cachedArtist.Name);
            response.Embed.WithColor(accentColor);
        }

        if (displayRoleSelector)
        {
            if (PublicProperties.PremiumServers.ContainsKey(context.DiscordGuild.Id))
            {
                var allowedRoles =
                    new RoleMenuProperties($"{InteractionConstants.WhoKnowsRolePicker}:{cachedArtist.Id}")
                        .WithPlaceholder(context.Localize("shared.roleFilterPlaceholder"))
                        .WithMinValues(0)
                        .WithMaxValues(25);

                response.RoleMenu = allowedRoles;
            }
            else
            {
                //response.Components = new ActionRowProperties().WithButton(Constants.GetPremiumServer, disabled: true, customId: "1");
            }
        }

        return response;
    }

    public StringMenuProperties GetFilterSelectMenu(string customId, Guild guild,
        IDictionary<int, FullGuildUser> guildUsers)
    {
        var builder = new StringMenuProperties(customId);

        builder
            .WithPlaceholder("Set filter options")
            .WithMinValues(0);

        if (guildUsers.Any(a => a.Value.BlockedFromWhoKnows))
        {
            builder.AddOptions(new StringMenuSelectOptionProperties("Blocked users",
                "Filter out users you've manually blocked").WithValue("blocked-users").WithDefault(true));
        }

        return builder;
    }

    public async Task<ResponseModel> GlobalWhoKnowsArtistAsync(
        ContextModel context,
        WhoKnowsSettings settings)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Embed,
        };

        var artistSearch = await this._artistsService.SearchArtist(response, context.DiscordUser, context.Localizer,
            settings.NewSearchValue, context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm,
            useCachedArtists: true, userId: context.ContextUser.UserId, redirectsEnabled: settings.RedirectsEnabled,
            interactionId: context.InteractionId,
            referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);
        if (artistSearch.Artist == null)
        {
            return artistSearch.Response;
        }

        var cachedArtist = await this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist,
            artistSearch.Artist.ArtistName, settings.RedirectsEnabled);

        var safeForChannel =
            await this._censorService.IsSafeForChannel(context.DiscordGuild, context.DiscordChannel, cachedArtist.Name);
        var imgUrl = cachedArtist.SpotifyImageUrl;

        if (safeForChannel == CensorService.CensorResult.NotSafe)
        {
            imgUrl = null;
        }

        var usersWithArtist =
            await this._whoKnowsArtistService.GetGlobalUsersForArtists(context.DiscordGuild,
                artistSearch.Artist.ArtistName);

        var filteredUsersWithArtist =
            await this._whoKnowsService.FilterGlobalUsersAsync(usersWithArtist, settings.QualityFilterDisabled);

        filteredUsersWithArtist = await WhoKnowsService.AddOrReplaceUserToIndexList(filteredUsersWithArtist,
            context.ContextUser, artistSearch.Artist.ArtistName, context.DiscordGuild,
            artistSearch.Artist.UserPlaycount);

        var privacyLevel = PrivacyLevel.Global;

        if (context.DiscordGuild != null)
        {
            var guildUsers = await this._guildService.GetGuildUsers(context.DiscordGuild.Id);

            filteredUsersWithArtist =
                WhoKnowsService.ShowGuildMembersInGlobalWhoKnowsAsync(filteredUsersWithArtist, guildUsers);

            if (settings.AdminView)
            {
                privacyLevel = PrivacyLevel.Server;
            }
        }

        if (settings.ResponseMode == WhoKnowsResponseMode.Image)
        {
            using var image = await this._puppeteerService.GetWhoKnows("WhoKnows", context.Localize("shared.whoknows.imageGlobal"), imgUrl,
                artistSearch.Artist.ArtistName,
                filteredUsersWithArtist, context.ContextUser.UserId, privacyLevel, context.NumberFormat,
                hidePrivateUsers: settings.HidePrivateUsers);

            var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            response.Stream = encoded.AsStream(true);
            response.FileName = $"global-whoknows-{artistSearch.Artist.ArtistName}.png";
            response.ResponseType = ResponseType.ImageOnly;

            if (safeForChannel == CensorService.CensorResult.Nsfw)
            {
                response.Spoiler = true;
                response.Embed.WithTitle(context.Localize("artist.whoknows.nsfwReveal"));
                response.ResponseType = ResponseType.ImageWithEmbed;
            }

            return response;
        }

        var title = context.Localize("artist.whoknows.titleGlobal",
            ("artist", $"{artistSearch.Artist.ArtistName}{ArtistsService.IsArtistBirthday(cachedArtist?.StartDate)}"));

        var footer = new StringBuilder();
        if (artistSearch.IsRandom)
        {
            footer.AppendLine(
                context.LocalizeCount("artist.randomPosition",
                    artistSearch.RandomArtistPlaycount.GetValueOrDefault(),
                    ("position", artistSearch.RandomArtistPosition.Format(context.NumberFormat))));
        }

        if (cachedArtist?.ArtistGenres != null && cachedArtist.ArtistGenres.Any())
        {
            footer.AppendLine($"{GenreService.GenresToString(cachedArtist.ArtistGenres.ToList())}");
        }

        footer = WhoKnowsService.GetGlobalWhoKnowsFooter(footer, settings, context);

        if (filteredUsersWithArtist.Any() && filteredUsersWithArtist.Count > 1)
        {
            var globalListeners = filteredUsersWithArtist.Count;
            var globalPlaycount = filteredUsersWithArtist.Sum(a => a.Playcount);
            var avgPlaycount = filteredUsersWithArtist.Average(a => a.Playcount);

            footer.AppendLine(context.Localize("artist.whoknows.globalStats",
                ("listeners", context.LocalizeCount("shared.listeners", globalListeners)),
                ("plays", context.LocalizeCount("shared.plays", globalPlaycount)),
                ("avg", ((int)avgPlaycount).Format(context.NumberFormat))));
        }

        var closeFriendUserIds = await this._friendsService.GetCloseFriendUserIdsAsync(context.ContextUser);

        if (settings.ResponseMode == WhoKnowsResponseMode.Pagination)
        {
            var paginator = WhoKnowsService.CreateWhoKnowsPaginator(filteredUsersWithArtist,
                context.ContextUser.UserId, privacyLevel, context.Localizer,
                title, footer.ToString(), hidePrivateUsers: settings.HidePrivateUsers, closeFriendUserIds: closeFriendUserIds);

            response.ResponseType = ResponseType.Paginator;
            response.ComponentPaginator = paginator;
            return response;
        }

        var serverUsers = WhoKnowsService.WhoKnowsListToString(filteredUsersWithArtist, context.ContextUser.UserId,
            privacyLevel, context.Localizer, hidePrivateUsers: settings.HidePrivateUsers, closeFriendUserIds: closeFriendUserIds);
        if (filteredUsersWithArtist.Count == 0)
        {
            serverUsers = context.Localize("artist.whoknows.nobodyGlobal");
        }

        response.Embed.WithDescription(serverUsers);

        response.Embed.WithTitle(title);

        if (Uri.IsWellFormedUriString(artistSearch.Artist.ArtistUrl, UriKind.Absolute))
        {
            response.Embed.WithUrl(artistSearch.Artist.ArtistUrl);
        }

        response.EmbedFooter.WithText(footer.ToString());
        response.Embed.WithFooter(response.EmbedFooter);

        if (imgUrl != null && safeForChannel == CensorService.CensorResult.Safe)
        {
            response.Embed.WithThumbnail(imgUrl);

            var accentColor = await this._artistsService.GetArtistAccentColorAsync(
                imgUrl, cachedArtist.Id, cachedArtist.Name);
            response.Embed.WithColor(accentColor);
        }

        return response;
    }

    public async Task<ResponseModel> FriendsWhoKnowArtistAsync(ContextModel context,
        WhoKnowsResponseMode mode,
        string artistValues, bool redirectsEnabled)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Embed,
        };

        if (context.ContextUser.Friends?.Any() != true)
        {
            response.Embed.WithDescription(context.Localize("shared.whoknows.noFriends",
                ("command", $"{context.Prefix}addfriends {Constants.UserMentionOrLfmUserNameExample.Replace("`", "")}")));
            response.CommandResponse = CommandResponse.NotFound;
            return response;
        }

        var artistSearch = await this._artistsService.SearchArtist(response, context.DiscordUser, context.Localizer, artistValues,
            context.ContextUser.UserNameLastFM, context.ContextUser.SessionKeyLastFm, useCachedArtists: true,
            userId: context.ContextUser.UserId, redirectsEnabled: redirectsEnabled,
            interactionId: context.InteractionId,
            referencedMessage: context.ReferencedMessage, discordGuildId: context.DiscordGuild?.Id);
        if (artistSearch.Artist == null)
        {
            return artistSearch.Response;
        }

        var cachedArtist =
            await this._musicDataFactory.GetOrStoreArtistAsync(artistSearch.Artist, artistSearch.Artist.ArtistName,
                redirectsEnabled);

        var safeForChannel =
            await this._censorService.IsSafeForChannel(context.DiscordGuild, context.DiscordChannel, cachedArtist.Name);
        var imgUrl = cachedArtist.SpotifyImageUrl;

        if (safeForChannel == CensorService.CensorResult.NotSafe)
        {
            imgUrl = null;
        }

        var guild = await this._guildService.GetGuildForWhoKnows(context.DiscordGuild?.Id);
        var guildUsers = await this._guildService.GetGuildUsers(context.DiscordGuild?.Id);

        var usersWithArtist = await this._whoKnowsArtistService.GetFriendUsersForArtists(context.DiscordGuild,
            guildUsers, guild?.GuildId ?? 0, context.ContextUser.UserId, artistSearch.Artist.ArtistName);

        usersWithArtist = await WhoKnowsService.AddOrReplaceUserToIndexList(usersWithArtist, context.ContextUser,
            artistSearch.Artist.ArtistName, context.DiscordGuild, artistSearch.Artist.UserPlaycount);
        var userTitle = await this._userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);

        if (mode == WhoKnowsResponseMode.Image)
        {
            using var image = await this._puppeteerService.GetWhoKnows("WhoKnows",
                context.Localize("shared.whoknows.imageFromFriends", ("user", userTitle)),
                imgUrl, artistSearch.Artist.ArtistName,
                usersWithArtist, context.ContextUser.UserId, PrivacyLevel.Server, context.NumberFormat);

            var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            response.Stream = encoded.AsStream(true);
            response.FileName = $"friends-whoknow-{artistSearch.Artist.ArtistName}.png";
            response.ResponseType = ResponseType.ImageOnly;

            if (safeForChannel == CensorService.CensorResult.Nsfw)
            {
                response.Spoiler = true;
                response.Embed.WithTitle(context.Localize("artist.whoknows.nsfwReveal"));
                response.ResponseType = ResponseType.ImageWithEmbed;
            }

            return response;
        }

        var title = context.Localize("artist.whoknows.titleFriends", ("artist", cachedArtist.Name));

        var footer = new StringBuilder();

        if (cachedArtist.ArtistGenres != null && cachedArtist.ArtistGenres.Any())
        {
            footer.AppendLine($"{GenreService.GenresToString(cachedArtist.ArtistGenres.ToList())}");
        }

        var amountOfHiddenFriends = context.ContextUser.Friends.Count(c => !c.FriendUserId.HasValue);
        if (amountOfHiddenFriends > 0)
        {
            footer.AppendLine(context.LocalizeCount("artist.whoknows.hiddenFriends", amountOfHiddenFriends));
        }

        if (usersWithArtist.Any() && usersWithArtist.Count > 1)
        {
            var globalListeners = usersWithArtist.Count;
            var globalPlaycount = usersWithArtist.Sum(a => a.Playcount);
            var avgPlaycount = usersWithArtist.Average(a => a.Playcount);

            footer.AppendLine(context.Localize("shared.whoknows.friendsStats",
                ("listeners", context.LocalizeCount("shared.listeners", globalListeners)),
                ("plays", context.LocalizeCount("shared.plays", globalPlaycount)),
                ("avg", ((int)avgPlaycount).Format(context.NumberFormat))));
        }

        footer.AppendLine(context.Localize("artist.whoknows.friendsWhoKnowFor", ("user", userTitle)));

        var closeFriendUserIds = await this._friendsService.GetCloseFriendUserIdsAsync(context.ContextUser);

        if (mode == WhoKnowsResponseMode.Pagination)
        {
            var paginator = WhoKnowsService.CreateWhoKnowsPaginator(usersWithArtist,
                context.ContextUser.UserId, PrivacyLevel.Server, context.Localizer,
                title, footer.ToString(), closeFriendUserIds: closeFriendUserIds);

            response.ResponseType = ResponseType.Paginator;
            response.ComponentPaginator = paginator;
            return response;
        }

        var serverUsers =
            WhoKnowsService.WhoKnowsListToString(usersWithArtist, context.ContextUser.UserId, PrivacyLevel.Server,
                context.Localizer, closeFriendUserIds: closeFriendUserIds);
        if (usersWithArtist.Count == 0)
        {
            serverUsers = context.Localize("artist.whoknows.nobodyFriends");
        }

        response.Embed.WithDescription(serverUsers);

        response.Embed.WithTitle(title);

        if (Uri.IsWellFormedUriString(cachedArtist.LastFmUrl, UriKind.Absolute))
        {
            response.Embed.WithUrl(cachedArtist.LastFmUrl);
        }

        response.EmbedFooter.WithText(footer.ToString());
        response.Embed.WithFooter(response.EmbedFooter);

        if (imgUrl != null && safeForChannel == CensorService.CensorResult.Safe)
        {
            response.Embed.WithThumbnail(imgUrl);

            var accentColor = await this._artistsService.GetArtistAccentColorAsync(
                imgUrl, cachedArtist.Id, cachedArtist.Name);
            response.Embed.WithColor(accentColor);
        }

        return response;
    }

    public async Task<ResponseModel> TasteAsync(
        ContextModel context,
        EmbedSize embedSize,
        TimeSettingsModel timeSettings,
        UserSettingsModel userSettings)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        var ownLastFmUsername = context.ContextUser.UserNameLastFM;
        string lastfmToCompare = null;

        if (userSettings.DifferentUser)
        {
            lastfmToCompare = userSettings.UserNameLastFm;
        }

        if (lastfmToCompare == null)
        {
            if (userSettings.DifferentUser)
            {
                response.ComponentsContainer.AddComponent(
                    new TextDisplayProperties(context.Localize("taste.userNotFmbot")));
                response.CommandResponse = CommandResponse.NotFound;
            }
            else
            {
                response.ComponentsContainer.AddComponent(
                    new TextDisplayProperties(context.Localize("taste.mentionPrompt",
                        ("commandOne", $"{context.Prefix}taste @user"),
                        ("commandTwo", $"{context.Prefix}taste lastfmname"))));
                response.CommandResponse = CommandResponse.WrongInput;
            }

            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            return response;
        }

        if (string.Equals(lastfmToCompare, ownLastFmUsername, StringComparison.OrdinalIgnoreCase))
        {
            response.ComponentsContainer.AddComponent(
                new TextDisplayProperties(context.Localize("taste.compareWithSelf",
                    ("command", $"{context.Prefix}topartists"))));
            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            response.CommandResponse = CommandResponse.WrongInput;
            return response;
        }

        var ownArtistsTask = this._dataSourceFactory.GetTopArtistsAsync(ownLastFmUsername, timeSettings, 1000);
        var otherArtistsTask = this._dataSourceFactory.GetTopArtistsAsync(lastfmToCompare, timeSettings, 1000);

        var ownArtists = await ownArtistsTask;
        var otherArtists = await otherArtistsTask;

        if (!ownArtists.Success || ownArtists.Content == null)
        {
            response.Embed.ErrorResponse(ownArtists.Error, ownArtists.Message, "taste", context.Localizer, context.DiscordUser,
                "artistList");
            response.CommandResponse = CommandResponse.LastFmError;
            response.ResponseType = ResponseType.Embed;
            response.WithLastFmErrorGraph(ownArtists.Error);
            return response;
        }

        if (!otherArtists.Success || otherArtists.Content == null)
        {
            response.Embed.ErrorResponse(otherArtists.Error, otherArtists.Message, "taste", context.Localizer, context.DiscordUser,
                "artistList");
            response.CommandResponse = CommandResponse.LastFmError;
            response.ResponseType = ResponseType.Embed;
            response.WithLastFmErrorGraph(otherArtists.Error);
            return response;
        }

        if (ownArtists.Content.TopArtists == null || ownArtists.Content.TopArtists.Count == 0 ||
            otherArtists.Content.TopArtists == null || otherArtists.Content.TopArtists.Count == 0)
        {
            response.Text = context.Localize("taste.noArtistPlays");
            response.ResponseType = ResponseType.Text;
            response.CommandResponse = CommandResponse.NoScrobbles;
            return response;
        }

        var amount = embedSize switch
        {
            EmbedSize.Default => 14,
            EmbedSize.Small => 7,
            EmbedSize.Large => 28,
            _ => 14
        };

        var url = LastfmUrlExtensions.GetUserUrl(lastfmToCompare, $"/library/artists?{timeSettings.UrlParameter}");

        var ownName = context.DiscordUser.GetDisplayName();
        var otherName = userSettings.DisplayName;

        if (context.DiscordGuild?.Users.TryGetValue(context.ContextUser.DiscordUserId, out var discordGuildUser) == true)
        {
            ownName = discordGuildUser.GetDisplayName();
        }

        var ownTopArtists =
            ownArtists.Content.TopArtists.Select(s => new TasteItem(s.ArtistName, s.UserPlaycount)).ToList();
        var otherTopArtists =
            otherArtists.Content.TopArtists.Select(s => new TasteItem(s.ArtistName, s.UserPlaycount)).ToList();

        var ownWithDiscogs = await this._userService.GetUserWithDiscogs(context.ContextUser.DiscordUserId);
        var otherWithDiscogs = await this._userService.GetUserWithDiscogs(userSettings.DiscordUserId);

        var rawData = new TasteRawData
        {
            OwnUsername = ownLastFmUsername,
            OtherUsername = lastfmToCompare,
            OwnName = ownName,
            OtherName = otherName,
            Url = url,
            TimeDescription = context.Localizer.PeriodLabel(timeSettings),
            OwnTopArtists = ownTopArtists,
            OtherTopArtists = otherTopArtists,
        };

        await EnrichTasteRawDataAsync(rawData, ownArtists.Content.TopArtists, otherArtists.Content.TopArtists,
            ownWithDiscogs, otherWithDiscogs);

        var cacheModel = new TasteCacheModel
        {
            AccentColor = await UserService.GetAccentColor(context.ContextUser, context.DiscordGuild),
            Amount = amount,
            RawData = rawData,
            Localizer = context.Localizer,
            Pages = BuildTastePages(this._artistsService, rawData, amount, context.Localizer)
        };

        if (timeSettings.TimePeriod == TimePeriod.AllTime)
        {
            _ = Task.Run(() =>
                this._smallIndexRepository.UpdateUserArtists(context.ContextUser, ownArtists.Content.TopArtists));
        }

        var cacheKey = Guid.NewGuid().ToString("N")[..8];
        this._cache.Set($"taste-{cacheKey}", cacheModel, TimeSpan.FromMinutes(10));

        BuildTastePage(response, cacheModel, 0, cacheKey,
            context.ContextUser.DiscordUserId, userSettings.DiscordUserId,
            timeSettings.Description, amount);
        return response;
    }

    private async Task EnrichTasteRawDataAsync(
        TasteRawData rawData,
        IReadOnlyList<TopArtist> ownTopArtistsFull,
        IReadOnlyList<TopArtist> otherTopArtistsFull,
        Persistence.Domain.Models.User ownUserWithDiscogs,
        Persistence.Domain.Models.User otherUserWithDiscogs)
    {
        var ownGenresTask = this._genreService.GetTopGenresForTopArtists(ownTopArtistsFull);
        var otherGenresTask = this._genreService.GetTopGenresForTopArtists(otherTopArtistsFull);
        var ownCountriesTask = this._countryService.GetTopCountriesForTopArtists(ownTopArtistsFull, true);
        var otherCountriesTask = this._countryService.GetTopCountriesForTopArtists(otherTopArtistsFull, true);

        await Task.WhenAll(ownGenresTask, otherGenresTask, ownCountriesTask, otherCountriesTask);

        var ownTopGenres = await ownGenresTask;
        var otherTopGenres = await otherGenresTask;
        if (ownTopGenres.Any() && otherTopGenres.Any())
        {
            rawData.OwnTopGenres = ownTopGenres.Select(s => new TasteItem(s.GenreName, s.UserPlaycount.Value)).ToList();
            rawData.OtherTopGenres = otherTopGenres.Select(s => new TasteItem(s.GenreName, s.UserPlaycount.Value)).ToList();
        }

        var ownTopCountries = await ownCountriesTask;
        var otherTopCountries = await otherCountriesTask;
        if (ownTopCountries.Any() && otherTopCountries.Any())
        {
            rawData.OwnTopCountries = ownTopCountries.Select(s => new TasteItem(s.CountryName, s.UserPlaycount.Value)).ToList();
            rawData.OtherTopCountries = otherTopCountries.Select(s => new TasteItem(s.CountryName, s.UserPlaycount.Value)).ToList();
        }

        if (ownUserWithDiscogs?.UserDiscogs != null && otherUserWithDiscogs?.UserDiscogs != null)
        {
            var ownReleases = await this._discogsService.GetUserCollection(ownUserWithDiscogs.UserId);
            var otherReleases = await this._discogsService.GetUserCollection(otherUserWithDiscogs.UserId);

            rawData.OwnDiscogsArtists = ownReleases.GroupBy(s => s.Release.Artist)
                .Select(g => new TasteItem(g.Key, g.Count())).ToList();
            rawData.OtherDiscogsArtists = otherReleases.GroupBy(s => s.Release.Artist)
                .Select(g => new TasteItem(g.Key, g.Count())).ToList();
            rawData.DiscogsOwnUsername = ownUserWithDiscogs.UserDiscogs.Username;
            rawData.DiscogsOtherUsername = otherUserWithDiscogs.UserDiscogs.Username;
            rawData.DiscogsUrl = $"{Constants.DiscogsUserUrl}{rawData.DiscogsOtherUsername}/collection";
        }
    }

    private static List<TastePageData> BuildTastePages(ArtistsService artistsService, TasteRawData raw, int amount,
        Localizer localizer)
    {
        var pages = new List<TastePageData>();
        var sanitizedOwnName = StringExtensions.Sanitize(raw.OwnName);
        var sanitizedOtherName = StringExtensions.Sanitize(raw.OtherName);

        var artistTaste = artistsService.GetTableTaste(raw.OwnTopArtists, raw.OtherTopArtists, amount, localizer,
            raw.TimeDescription, raw.OwnUsername, raw.OtherUsername,
            localizer.Translate("taste.columnArtist"), localizer.Translate("taste.noArtistMatches", ("emote", NoMatchesEmote)));
        pages.Add(new TastePageData
        {
            Label = localizer.Translate("taste.tabArtists"),
            Title = localizer.Translate("taste.titleArtists", ("userOne", sanitizedOwnName), ("userTwo", sanitizedOtherName)),
            Content = artistTaste.result,
            Url = raw.Url
        });

        if (raw.OwnTopGenres != null && raw.OtherTopGenres != null)
        {
            var genreTaste = artistsService.GetTableTaste(raw.OwnTopGenres, raw.OtherTopGenres, amount, localizer,
                raw.TimeDescription, raw.OwnUsername, raw.OtherUsername,
                localizer.Translate("taste.columnGenre"), localizer.Translate("taste.noGenreMatches", ("emote", NoMatchesEmote)));
            pages.Add(new TastePageData
            {
                Label = localizer.Translate("taste.tabGenres"),
                Title = localizer.Translate("taste.titleGenres", ("userOne", sanitizedOwnName), ("userTwo", sanitizedOtherName)),
                Content = genreTaste.result,
                Url = raw.Url
            });
        }

        if (raw.OwnTopCountries != null && raw.OtherTopCountries != null)
        {
            var countryTaste = artistsService.GetTableTaste(raw.OwnTopCountries, raw.OtherTopCountries, amount, localizer,
                raw.TimeDescription, raw.OwnUsername, raw.OtherUsername,
                localizer.Translate("taste.columnCountry"), localizer.Translate("taste.noCountryMatches", ("emote", NoMatchesEmote)));
            pages.Add(new TastePageData
            {
                Label = localizer.Translate("taste.tabCountries"),
                Title = localizer.Translate("taste.titleCountries", ("userOne", sanitizedOwnName), ("userTwo", sanitizedOtherName)),
                Content = countryTaste.result,
                Url = raw.Url
            });
        }

        if (raw.OwnDiscogsArtists != null && raw.OtherDiscogsArtists != null)
        {
            var discogsTaste = artistsService.GetTableTaste(raw.OwnDiscogsArtists, raw.OtherDiscogsArtists, amount, localizer,
                raw.TimeDescription, raw.DiscogsOwnUsername, raw.DiscogsOtherUsername,
                localizer.Translate("taste.columnArtist"), localizer.Translate("taste.noArtistMatches", ("emote", NoMatchesEmote)));
            pages.Add(new TastePageData
            {
                Label = "Discogs",
                Title = localizer.Translate("taste.titleDiscogs", ("userOne", sanitizedOwnName), ("userTwo", sanitizedOtherName)),
                Content = discogsTaste.result,
                Url = raw.DiscogsUrl
            });
        }

        return pages;
    }

    private const string NoMatchesEmote = "<:404:882220605783560222>";

    public static void BuildTastePage(ResponseModel response, TasteCacheModel cacheModel, int pageIndex,
        string cacheKey, ulong ownDiscordId, ulong otherDiscordId, string timePeriodKey, int amount)
    {
        var pages = cacheModel.Pages;
        if (pageIndex >= pages.Count)
        {
            pageIndex = 0;
        }

        var page = pages[pageIndex];
        var container = response.ComponentsContainer;

        if (cacheModel.AccentColor != DiscordConstants.LastFmColorRed)
        {
            container.WithAccentColor(cacheModel.AccentColor);
        }

        container.WithTextDisplay($"### {StringExtensions.MarkdownLink(page.Title, page.Url)}");
        container.WithTextDisplay(page.Content);

        var tabRow = new ActionRowProperties();
        for (var i = 0; i < pages.Count; i++)
        {
            var isActive = i == pageIndex;
            var tabPage = pages[i];
            tabRow.WithButton(
                tabPage.Label,
                customId: $"{InteractionConstants.Taste.Tab}:{cacheKey}:{i}:{ownDiscordId}:{otherDiscordId}:{timePeriodKey}:{amount}",
                style: isActive ? ButtonStyle.Primary : ButtonStyle.Secondary,
                disabled: isActive);
        }

        var toggledAmount = amount == 28 ? 14 : 28;
        tabRow.WithButton(
            null,
            customId: $"{InteractionConstants.Taste.Tab}:{cacheKey}:{pageIndex}:{ownDiscordId}:{otherDiscordId}:{timePeriodKey}:{toggledAmount}",
            style: ButtonStyle.Secondary,
            emote: amount == 28 ? EmojiProperties.Custom(1483232860755460117) : EmojiProperties.Custom(1483232894318149692));

        container.WithActionRow(tabRow);
    }

    public void SwitchTasteAmount(TasteCacheModel cacheModel, int newAmount)
    {
        if (cacheModel.Amount == newAmount)
        {
            return;
        }

        cacheModel.Pages = BuildTastePages(this._artistsService, cacheModel.RawData, newAmount, cacheModel.Localizer);
        cacheModel.Amount = newAmount;
    }

    public async Task<ResponseModel> RebuildTasteAsync(
        ulong ownDiscordId,
        ulong otherDiscordId,
        string timePeriodKey,
        int amount,
        int pageIndex,
        DiscordGuild guild,
        Localizer localizer)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2,
        };

        var ownUser = await this._userService.GetUserWithDiscogs(ownDiscordId);
        var otherUser = await this._userService.GetUserWithDiscogs(otherDiscordId);

        if (ownUser == null || otherUser == null ||
            string.IsNullOrEmpty(ownUser.UserNameLastFM) || string.IsNullOrEmpty(otherUser.UserNameLastFM))
        {
            return response;
        }

        var timeSettings = SettingService.GetTimePeriod(timePeriodKey);

        var ownArtistsTask = this._dataSourceFactory.GetTopArtistsAsync(ownUser.UserNameLastFM, timeSettings, 1000);
        var otherArtistsTask = this._dataSourceFactory.GetTopArtistsAsync(otherUser.UserNameLastFM, timeSettings, 1000);

        var ownArtists = await ownArtistsTask;
        var otherArtists = await otherArtistsTask;

        if (!ownArtists.Success || ownArtists.Content?.TopArtists == null ||
            !otherArtists.Success || otherArtists.Content?.TopArtists == null)
        {
            return response;
        }

        string ownName;
        string otherName;

        if (guild?.Users.TryGetValue(ownDiscordId, out var discordGuildUser) == true)
        {
            ownName = discordGuildUser.GetDisplayName();
        }
        else
        {
            var discordUser = await this._client.Rest.GetUserAsync(ownDiscordId);
            ownName = discordUser.GetDisplayName();
        }

        if (guild?.Users.TryGetValue(otherDiscordId, out var otherDiscordGuildUser) == true)
        {
            otherName = otherDiscordGuildUser.GetDisplayName();
        }
        else
        {
            var discordUser = await this._client.Rest.GetUserAsync(otherDiscordId);
            otherName = discordUser.GetDisplayName();
        }

        var url = LastfmUrlExtensions.GetUserUrl(otherUser.UserNameLastFM, $"/library/artists?{timeSettings.UrlParameter}");

        var rawData = new TasteRawData
        {
            OwnUsername = ownUser.UserNameLastFM,
            OtherUsername = otherUser.UserNameLastFM,
            OwnName = ownName,
            OtherName = otherName,
            Url = url,
            TimeDescription = localizer.PeriodLabel(timeSettings),
            OwnTopArtists = ownArtists.Content.TopArtists.Select(s => new TasteItem(s.ArtistName, s.UserPlaycount)).ToList(),
            OtherTopArtists = otherArtists.Content.TopArtists.Select(s => new TasteItem(s.ArtistName, s.UserPlaycount)).ToList(),
        };

        await EnrichTasteRawDataAsync(rawData, ownArtists.Content.TopArtists, otherArtists.Content.TopArtists,
            ownUser, otherUser);

        var cacheModel = new TasteCacheModel
        {
            AccentColor = await UserService.GetAccentColor(ownUser, guild),
            Amount = amount,
            RawData = rawData,
            Localizer = localizer,
            Pages = BuildTastePages(this._artistsService, rawData, amount, localizer)
        };

        var cacheKey = Guid.NewGuid().ToString("N")[..8];
        this._cache.Set($"taste-{cacheKey}", cacheModel, TimeSpan.FromMinutes(10));

        BuildTastePage(response, cacheModel, pageIndex, cacheKey, ownDiscordId, otherDiscordId,
            timePeriodKey, amount);
        return response;
    }

    public async Task<ResponseModel> AffinityAsync(
        ContextModel context,
        UserSettingsModel userSettings,
        Guild guild,
        IDictionary<int, FullGuildUser> guildUsers,
        bool largeGuild)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Paginator,
        };

        var bypassCache = false;
        if (!guildUsers.ContainsKey(userSettings.UserId))
        {
            try
            {
                var guildUser = await context.DiscordGuild.GetUserAsync(userSettings.DiscordUserId);
                if (guildUser != null)
                {
                    await this._indexService.AddOrUpdateGuildUser(guildUser, false);
                    bypassCache = true;
                }
            }
            catch (RestException)
            {
            }
        }

        var guildTopAllTimeTask =
            this._whoKnowsArtistService.GetAllTimeTopArtistForGuild(guild.GuildId, largeGuild, bypassCache);
        var guildTopQuarterlyTask =
            this._whoKnowsArtistService.GetQuarterlyTopArtistForGuild(guild.GuildId, largeGuild, bypassCache);

        var guildTopAllTime = await guildTopAllTimeTask;
        var guildTopQuarterly = await guildTopQuarterlyTask;

        var ownAllTime = guildTopAllTime.Where(w => w.UserId == userSettings.UserId).ToList();
        var ownQuarterly = guildTopQuarterly.Where(w => w.UserId == userSettings.UserId).ToList();

        var concurrentNeighbors =
            await this._whoKnowsArtistService.GetAffinity(guildTopAllTime, ownAllTime, guildTopQuarterly, ownQuarterly);

        var filter = GuildService.FilterGuildUsers(guildUsers, guild);
        var filteredUserIds = filter.FilteredGuildUsers
            .Keys
            .Distinct()
            .ToHashSet();

        concurrentNeighbors.TryGetValue(userSettings.UserId, out var self);

        if (self == null && !bypassCache && guildUsers.ContainsKey(userSettings.UserId))
        {
            var retryAllTimeTask = this._whoKnowsArtistService.GetAllTimeTopArtistForGuild(guild.GuildId, largeGuild, true);
            var retryQuarterlyTask = this._whoKnowsArtistService.GetQuarterlyTopArtistForGuild(guild.GuildId, largeGuild, true);

            guildTopAllTime = await retryAllTimeTask;
            guildTopQuarterly = await retryQuarterlyTask;

            ownAllTime = guildTopAllTime.Where(w => w.UserId == userSettings.UserId).ToList();
            ownQuarterly = guildTopQuarterly.Where(w => w.UserId == userSettings.UserId).ToList();

            concurrentNeighbors =
                await this._whoKnowsArtistService.GetAffinity(guildTopAllTime, ownAllTime, guildTopQuarterly, ownQuarterly);

            concurrentNeighbors.TryGetValue(userSettings.UserId, out self);
        }

        if (self == null)
        {
            response.Embed.WithDescription(
                "Sorry, you are not added to this server yet or you are not in the results. Run `/refreshmembers`, wait a bit and try again.");
            response.ResponseType = ResponseType.Embed;
            response.CommandResponse = CommandResponse.NotFound;
            return response;
        }

        var neighbors = concurrentNeighbors
            .Where(w => filteredUserIds.Contains(w.Key))
            .ToDictionary(d => d.Key, d => d.Value);

        var neighborPages = neighbors
            .Where(w => w.Key != userSettings.UserId)
            .OrderByDescending(o => o.Value.TotalPoints)
            .Take(120)
            .Chunk(12)
            .ToList();

        var pageCounter = 1;
        var pages = new List<PageBuilder>();
        foreach (var page in neighborPages)
        {
            var pageString = new StringBuilder();
            foreach (var neighbor in page)
            {
                guildUsers.TryGetValue(neighbor.Key, out var guildUser);
                pageString.AppendLine(
                    $"**{CalculateAffinityPercentage(neighbor.Value.TotalPoints, self.TotalPoints)}** — " +
                    $"**{StringExtensions.MarkdownLink(guildUser?.UserName, LastfmUrlExtensions.GetUserUrl(guildUser?.UserNameLastFM))}** — " +
                    $"`{CalculateAffinityPercentage(neighbor.Value.ArtistPoints, self.ArtistPoints)}` artists, " +
                    $"`{CalculateAffinityPercentage(neighbor.Value.GenrePoints, self.GenrePoints, 1)}` genres, " +
                    $"`{CalculateAffinityPercentage(neighbor.Value.CountryPoints, self.CountryPoints, 1)}` countries");
            }

            var pageFooter = new StringBuilder();
            pageFooter.Append(
                $"Page {pageCounter}/{neighborPages.Count} - {filteredUserIds.Count} .fmbot members in this server");

            pages.Add(new PageBuilder()
                .WithTitle($"Server neighbors for {userSettings.DisplayName}{userSettings.UserType.UserTypeToIcon()}")
                .WithColor(DiscordConstants.LastFmColorRed)
                .WithDescription(pageString.ToString())
                .WithFooter(pageFooter.ToString()));
            pageCounter++;
        }

        if (!neighborPages.Any())
        {
            pages.Add(new PageBuilder()
                .WithDescription("Could not find users with a similar music taste."));
        }

        response.ComponentPaginator = StringService.BuildComponentPaginator(pages);

        return response;
    }

    private static string CalculateAffinityPercentage(double neighborPoints, double ownPoints, int multiplier = 2)
    {
        var numberInfo = new NumberFormatInfo
        {
            PercentPositivePattern = 1
        };

        var result = neighborPoints / ownPoints * multiplier;

        if (result > 1)
        {
            result = 1;
        }

        return result.ToString("P0", numberInfo);
    }

    public async Task<ResponseModel> GetIceberg(
        ContextModel context,
        UserSettingsModel userSettings,
        TimeSettingsModel timeSettings)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ImageOnly
        };

        var topArtists =
            await this._dataSourceFactory.GetTopArtistsAsync(userSettings.UserNameLastFm, timeSettings, 500);

        if (!topArtists.Success)
        {
            response.Embed.ErrorResponse(topArtists.Error, topArtists.Message, "top tracks", context.Localizer, context.DiscordUser);
            response.CommandResponse = CommandResponse.LastFmError;
            response.ResponseType = ResponseType.Embed;
            response.WithLastFmErrorGraph(topArtists.Error);
            return response;
        }

        if (topArtists.Content?.TopArtists == null || !topArtists.Content.TopArtists.Any())
        {
            response.Embed.WithDescription(
                $"Sorry, you or the user you're searching for don't have any top artists in the selected time period.");
            response.Embed.WithColor(DiscordConstants.WarningColorOrange);
            response.CommandResponse = CommandResponse.NoScrobbles;
            response.ResponseType = ResponseType.Embed;
            return response;
        }

        var artists = await this._artistsService.GetArtistsPopularity(topArtists.Content.TopArtists);

        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "bot", "iceberg.png");
        var saveFile = !File.Exists(path);

        await using Stream gifStream = saveFile
            ? await this._dataSourceFactory.GetAlbumImageAsStreamAsync("https://fm.bot/img/bot/iceberg.png")
            : File.OpenRead(path);

        using var bitmap = SKBitmap.Decode(gifStream);

        if (saveFile)
        {
            await ChartService.SaveImageToCache(bitmap, path);
        }

        this._puppeteerService.CreatePopularityIcebergImage(bitmap,
            StringExtensions.TruncateLongString(userSettings.DisplayName, 16),
            timeSettings.Description, artists);

        var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        response.Stream = encoded.AsStream(true);
        response.FileName = "iceberg.png";

        return response;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Fergun.Interactive;
using FMBot.Bot.Extensions;
using FMBot.Bot.Factories;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Bot.Services;
using FMBot.Bot.Services.Guild;
using FMBot.Bot.Services.WhoKnows;
using FMBot.Domain.Enums;
using FMBot.Domain.Extensions;
using FMBot.Domain.Interfaces;
using FMBot.Domain.Models;
using FMBot.Domain.Types;
using FMBot.Images.Generators;
using NetCord.Rest;
using SkiaSharp;
using StringExtensions = FMBot.Bot.Extensions.StringExtensions;

namespace FMBot.Bot.Builders;

public class CountryBuilders(
    CountryService countryService,
    UserService userService,
    IDataSourceFactory dataSourceFactory,
    ArtistsService artistsService,
    PlayService playService,
    PuppeteerService puppeteerService,
    MusicDataFactory musicDataFactory,
    GuildService guildService,
    IndexService indexService,
    FriendsService friendsService)
{
    public async Task<ResponseModel> CountryAsync(
        ContextModel context,
        string countryOptions,
        UserSettingsModel userSettings)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Embed
        };

        if (context.ReferencedMessage != null)
        {
            var internalLookup = CommandContextExtensions.GetReferencedMusic(context.ReferencedMessage.Id)
                                 ??
                                 await userService.GetReferencedMusic(context.ReferencedMessage.Id);

            if (internalLookup?.Artist != null)
            {
                countryOptions = internalLookup.Artist;
            }
        }

        CountryInfo country = null;
        if (string.IsNullOrWhiteSpace(countryOptions))
        {
            var recentTracks = await dataSourceFactory.GetRecentTracksAsync(userSettings.UserNameLastFm, 1,
                true, userSettings.SessionKeyLastFm);

            if (GenericEmbedService.RecentScrobbleCallFailed(recentTracks))
            {
                return GenericEmbedService.RecentScrobbleCallFailedResponse(recentTracks,
                    userSettings.UserNameLastFm, context.Localizer);
            }

            var artistName = recentTracks.Content.RecentTracks.First().ArtistName;

            var foundCountry = countryService.GetValidCountry(artistName);

            if (foundCountry == null)
            {
                var artistCall =
                    await dataSourceFactory.GetArtistInfoAsync(artistName, userSettings.UserNameLastFm);
                if (artistCall.Success)
                {
                    var cachedArtist = await musicDataFactory.GetOrStoreArtistAsync(artistCall.Content);

                    switch (cachedArtist)
                    {
                        case { Mbid: null }:
                            response.Embed.WithDescription(context.Localize("country.artistNotFoundMusicBrainz",
                                ("artist", StringExtensions.Sanitize(cachedArtist.Name))));
                            response.CommandResponse = CommandResponse.NotFound;
                            response.ResponseType = ResponseType.Embed;
                            return response;
                        case { CountryCode: null }:
                            response.Embed.WithDescription(context.Localize("country.artistNoCountry",
                                ("artist", StringExtensions.Sanitize(cachedArtist.Name))));
                            response.CommandResponse = CommandResponse.NotFound;
                            response.ResponseType = ResponseType.Embed;
                            return response;
                    }

                    country = countryService.GetValidCountry(cachedArtist.CountryCode);
                }
            }
            else
            {
                country = foundCountry;
            }

            if (country != null)
            {
                var artist = await artistsService.GetArtistFromDatabase(artistName, requireSpotify: false);

                if (artist?.CountryCode == null)
                {
                    response.Embed.WithDescription(
                        artist == null
                            ? context.Localize("country.artistOrCountryNotFound")
                            : context.Localize("country.artistNoCountry",
                                ("artist", StringExtensions.Sanitize(artist.Name))));

                    response.CommandResponse = CommandResponse.NotFound;
                    response.ResponseType = ResponseType.Embed;
                    return response;
                }

                if (artist.SpotifyImageUrl != null)
                {
                    response.Embed.WithThumbnail(artist.SpotifyImageUrl);

                    var accentColor = await artistsService.GetArtistAccentColorAsync(
                        artist.SpotifyImageUrl, artist.Id, artist.Name);
                    response.Embed.WithColor(accentColor);
                }

                response.ReferencedMusic = new ReferencedMusic { Artist = artist.Name };

                var description = new StringBuilder();
                foundCountry = countryService.GetValidCountry(artist.CountryCode);

                if (foundCountry == null)
                {
                    response.Embed.WithDescription(context.Localize("country.unresolvableCountryCode",
                        ("artist", StringExtensions.Sanitize(artist.Name)),
                        ("code", StringExtensions.Sanitize(artist.CountryCode))));
                    response.CommandResponse = CommandResponse.NotFound;
                    response.ResponseType = ResponseType.Embed;
                    return response;
                }

                description.AppendLine(
                    $"### :flag_{foundCountry.Code.ToLower()}: {artist.Name}");
                description.AppendLine(
                    context.Localize("country.artistFrom", ("country", foundCountry.Name)) + " ");

                if (artist.Location != null &&
                    !string.Equals(artist.Location, foundCountry.Name, StringComparison.OrdinalIgnoreCase))
                {
                    description.AppendLine(
                        $"*{artist.Location}*");
                }

                response.Embed.WithDescription(description.ToString());

                response.Embed.WithFooter($"{context.Localize("country.source")}\n" +
                                          $"{context.Localize("country.footerAddCountry")}");

                response.ResponseType = ResponseType.Embed;
                return response;
            }
        }
        else
        {
            var foundCountry = countryService.GetValidCountry(countryOptions);

            if (foundCountry == null)
            {
                var artist = await artistsService.GetArtistFromDatabase(countryOptions, requireSpotify: false);

                if (artist is { CountryCode: null })
                {
                    var artistCall =
                        await dataSourceFactory.GetArtistInfoAsync(artist.Name,
                            userSettings.UserNameLastFm);
                    if (artistCall.Success)
                    {
                        artist = await musicDataFactory.GetOrStoreArtistAsync(artistCall.Content);
                    }
                }

                if (artist?.CountryCode != null)
                {
                    var description = new StringBuilder();

                    if (artist.SpotifyImageUrl != null)
                    {
                        response.Embed.WithThumbnail(artist.SpotifyImageUrl);

                        var accentColor = await artistsService.GetArtistAccentColorAsync(
                            artist.SpotifyImageUrl, artist.Id, artist.Name);
                        response.Embed.WithColor(accentColor);
                    }

                    foundCountry = countryService.GetValidCountry(artist.CountryCode);

                    if (foundCountry == null)
                    {
                        response.Embed.WithDescription(context.Localize("country.unresolvableCountryCode",
                            ("artist", StringExtensions.Sanitize(artist.Name)),
                            ("code", StringExtensions.Sanitize(artist.CountryCode))));
                        response.CommandResponse = CommandResponse.NotFound;
                        response.ResponseType = ResponseType.Embed;
                        return response;
                    }

                    description.AppendLine(
                        $"### :flag_{foundCountry.Code.ToLower()}: {artist.Name}");
                    description.AppendLine(
                        context.Localize("country.artistFrom", ("country", foundCountry.Name)) + " ");

                    if (artist.Location != null && !string.Equals(artist.Location, foundCountry.Name,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        description.AppendLine(
                            $"*{artist.Location}*");
                    }

                    response.ReferencedMusic = new ReferencedMusic { Artist = artist.Name };
                    response.Embed.WithDescription(description.ToString());

                    response.Embed.WithFooter($"{context.Localize("country.source")}\n" +
                                              $"{context.Localize("country.footerAddCountry")}");

                    response.ResponseType = ResponseType.Embed;
                    return response;
                }

                response.Embed.WithDescription(
                    artist == null
                        ? context.Localize("country.artistOrCountryNotFound")
                        : context.Localize("country.artistNoCountry",
                            ("artist", StringExtensions.Sanitize(artist.Name))));
                response.CommandResponse = CommandResponse.NotFound;
                response.ResponseType = ResponseType.Embed;
                return response;
            }

            country = foundCountry;
        }

        if (country == null)
        {
            response.Embed.WithDescription(context.Localize("country.noRegisteredCountry",
                ("command", $"{context.Prefix}country Netherlands")));
            response.CommandResponse = CommandResponse.NotFound;
            response.ResponseType = ResponseType.Embed;
            return response;
        }

        var countryArtists = await countryService.GetUserArtistsForCountry(userSettings.UserId, country.Code);

        if (!countryArtists.Any())
        {
            response.Embed.WithDescription(context.Localize("country.noTopArtists"));
            response.CommandResponse = CommandResponse.NotFound;
            response.ResponseType = ResponseType.Embed;
            return response;
        }

        var userTitle = await userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);
        if (userSettings.DifferentUser)
        {
            userTitle = context.Localize("shared.requestedByTitle",
                ("user", userSettings.UserNameLastFm),
                ("requester", userTitle));
        }

        var pages = new List<PageBuilder>();

        var title = context.Localize("country.topArtistsTitle",
            ("flag", $":flag_{country.Code.ToLower()}:"), ("country", country.Name), ("user", userTitle));

        var countryPages = countryArtists.ChunkBy(10);

        var counter = 1;
        var pageCounter = 1;
        foreach (var countryPage in countryPages)
        {
            var countryPageString = new StringBuilder();
            foreach (var genreArtist in countryPage)
            {
                countryPageString.AppendLine(
                    $"{counter}. **{genreArtist.ArtistName}** - *{context.LocalizeCount("shared.plays", genreArtist.UserPlaycount)}*");
                counter++;
            }

            if (country.Code == "UA")
            {
                countryPageString.AppendLine();
                countryPageString.AppendLine(
                    "<:ukraine:948301778464694272> [Stand For Ukraine](https://standforukraine.com/)");
            }

            var footer = $"{context.Localize("country.source")}\n" +
                         context.LocalizeCount("country.pageCounterArtists", countryArtists.Count,
                             ("page", pageCounter.ToString()), ("pages", countryPages.Count.ToString()),
                             ("scrobbles", context.LocalizeCount("footer.totalScrobbles", countryArtists.Sum(s => s.UserPlaycount))));

            pages.Add(new PageBuilder()
                .WithDescription(countryPageString.ToString())
                .WithTitle(title)
                .WithColor(DiscordConstants.LastFmColorRed)
                .WithUrl(
                    $"{LastfmUrlExtensions.GetUserUrl(userSettings.UserNameLastFm)}/library/artists?date_preset=ALL")
                .WithFooter(footer));
            pageCounter++;
        }

        response.ComponentPaginator = StringService.BuildComponentPaginator(pages);
        response.ResponseType = ResponseType.Paginator;
        return response;
    }

    public async Task<ResponseModel> TopCountriesAsync(ContextModel context,
        UserSettingsModel userSettings,
        TimeSettingsModel timeSettings,
        TopListSettings topListSettings,
        ResponseMode mode)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.Paginator
        };

        var requesterTitle = await userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser);

        var userTitle = !userSettings.DifferentUser
            ? requesterTitle
            : context.Localize("shared.requestedByTitle",
                ("user", userSettings.UserNameLastFm),
                ("requester", requesterTitle));

        var userUrl =
            $"{LastfmUrlExtensions.GetUserUrl(userSettings.UserNameLastFm)}/library/artists?{timeSettings.UrlParameter}";

        Response<TopArtistList> artists;
        var previousTopArtists = new List<TopArtist>();

        if (!timeSettings.UsePlays && timeSettings.TimePeriod != TimePeriod.AllTime)
        {
            artists = await dataSourceFactory.GetTopArtistsAsync(userSettings.UserNameLastFm,
                timeSettings, 1000, useCache: true);

            if (!artists.Success || artists.Content == null)
            {
                response.ComponentsContainer.ErrorResponse(artists.Error, artists.Message, "topcountries", context.Localizer, context.DiscordUser);
                response.CommandResponse = CommandResponse.LastFmError;
                response.ResponseType = ResponseType.ComponentsV2;
                response.WithLastFmErrorGraph(artists.Error);
                return response;
            }
        }
        else if (timeSettings.TimePeriod == TimePeriod.AllTime)
        {
            artists = new Response<TopArtistList>
            {
                Content = new TopArtistList
                {
                    TopArtists = await artistsService.GetUserAllTimeTopArtists(userSettings.UserId, true)
                }
            };
        }
        else
        {
            artists = new Response<TopArtistList>
            {
                Content = await playService.GetUserTopArtists(userSettings.UserId,
                    timeSettings.PlayDays.GetValueOrDefault())
            };
        }

        if (artists.Content.TopArtists == null || !artists.Content.TopArtists.Any())
        {
            response.ComponentsContainer.WithTextDisplay(context.Localize("errors.notEnoughTopArtists"));
            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            response.CommandResponse = CommandResponse.NoScrobbles;
            response.ResponseType = ResponseType.ComponentsV2;
            return response;
        }

        if (topListSettings.Billboard && timeSettings.BillboardStartDateTime.HasValue &&
            timeSettings.BillboardEndDateTime.HasValue)
        {
            var previousArtistsCall = await dataSourceFactory
                .GetTopArtistsForCustomTimePeriodAsync(userSettings.UserNameLastFm,
                    timeSettings.BillboardStartDateTime.Value, timeSettings.BillboardEndDateTime.Value, 200);

            if (previousArtistsCall.Success)
            {
                previousTopArtists.AddRange(previousArtistsCall.Content.TopArtists);
            }
        }

        var countries = await countryService.GetTopCountriesForTopArtists(artists.Content.TopArtists, true);
        var previousTopCountries = await countryService.GetTopCountriesForTopArtists(previousTopArtists, true);

        if (mode == ResponseMode.Image && countries.Any())
        {
            var totalPlays = await dataSourceFactory.GetScrobbleCountFromDateAsync(userSettings.UserNameLastFm,
                timeSettings.TimeFrom,
                userSettings.SessionKeyLastFm, timeSettings.TimeUntil);
            await artistsService.FillArtistImages(artists.Content.TopArtists);

            var validArtists = countries.First().Artists.Select(s => s.ArtistName.ToLower()).ToArray();
            var firstArtistImage =
                artists.Content.TopArtists
                    .FirstOrDefault(f => validArtists.Contains(f.ArtistName.ToLower()) && f.ArtistImageUrl != null)
                    ?.ArtistImageUrl;

            using var image = await puppeteerService.GetTopList(userTitle, context.Localize("country.topCountriesImageTitle"), "countries",
                timeSettings.Description,
                countries.Count, totalPlays.GetValueOrDefault(), firstArtistImage,
                countryService.GetTopListForTopCountries(countries), context.NumberFormat);

            var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            response.Stream = encoded.AsStream(true);
            response.FileName = $"top-countries-{userSettings.UserId}.png";
            response.ResponseType = ResponseType.ImageOnly;

            return response;
        }

        var titleUser = !userSettings.DifferentUser
            ? await userService.GetUserTitleAsync(context.DiscordGuild, context.DiscordUser, userUrl)
            : context.Localize("shared.requestedByTitle",
                ("user", StringExtensions.MarkdownLink(userSettings.UserNameLastFm, userUrl)),
                ("requester", StringExtensions.Sanitize(requesterTitle)));
        var title = context.Localize("country.topCountriesTitle",
            ("period", context.Localizer.PeriodLabel(timeSettings)),
            ("user", titleUser));

        var countryPages = countries.ChunkBy((int)topListSettings.EmbedSize);

        var counter = 1;
        var pageCounter = 1;
        var rnd = new Random().Next(0, 4);
        var pageDescriptions = new List<string>();
        var pageFooters = new List<string>();

        foreach (var countryPage in countryPages)
        {
            var countryPageString = new StringBuilder();
            foreach (var country in countryPage)
            {
                var name =
                    $"**{country.CountryName ?? country.CountryCode}** - *{context.LocalizeCount("shared.plays", country.UserPlaycount.GetValueOrDefault())}*";

                if (topListSettings.Billboard && previousTopCountries.Any())
                {
                    var previousTopGenre =
                        previousTopCountries.FirstOrDefault(f => f.CountryCode == country.CountryCode);
                    int? previousPosition =
                        previousTopGenre == null ? null : previousTopCountries.IndexOf(previousTopGenre);

                    countryPageString.AppendLine(StringService.GetBillboardLine($"`{country.Artists.Count}` · {name}",
                        counter - 1, previousPosition, false).Text);
                }
                else
                {
                    countryPageString.Append($"`{country.Artists.Count}` · ");
                    countryPageString.AppendLine(name);
                }

                counter++;
            }

            var footer = new StringBuilder();
            footer.AppendLine($"-# {context.Localize("country.source")}");
            footer.AppendLine($"-# {context.Localize("country.orderedByArtists")}");
            footer.AppendLine($"-# {context.LocalizeCount("country.pageCounterCountries", countries.Count,
                ("page", pageCounter.ToString()), ("pages", countryPages.Count.ToString()))}");

            if (topListSettings.Billboard)
            {
                footer.AppendLine($"-# {StringService.GetBillBoardSettingString(timeSettings, userSettings.RegisteredLastFm)}");
            }

            if (rnd == 1 && !topListSettings.Billboard && context.SelectMenu == null)
            {
                footer.AppendLine($"-# {context.Localize("shared.billboardHint")}");
            }

            pageDescriptions.Add(countryPageString.ToString());
            pageFooters.Add(footer.ToString());
            pageCounter++;
        }

        if (pageDescriptions.Count == 0)
        {
            response.ComponentsContainer.WithTextDisplay(context.Localize("errors.notEnoughTopArtists"));
            response.ComponentsContainer.WithAccentColor(DiscordConstants.WarningColorOrange);
            response.CommandResponse = CommandResponse.NoScrobbles;
            response.ResponseType = ResponseType.ComponentsV2;
            return response;
        }

        response.ComponentPaginator =
            StringService.BuildContainerPaginator($"### {title}", pageDescriptions, pageFooters,
                DiscordConstants.LastFmColorRed, context.SelectMenu);
        response.ResponseType = ResponseType.Paginator;
        return response;
    }

    public async Task<ResponseModel> GetTopCountryChart(
        ContextModel context,
        UserSettingsModel userSettings,
        TimeSettingsModel timeSettings,
        CountryChartTheme theme = CountryChartTheme.Dark)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ImageWithEmbed
        };

        var url =
            $"{LastfmUrlExtensions.GetUserUrl(userSettings.UserNameLastFm)}/library/artists?{timeSettings.UrlParameter}";
        var embedTitle = new StringBuilder();
        embedTitle.Append(context.Localize("country.chartTitle",
            ("period", context.Localizer.PeriodLabel(timeSettings)),
            ("url", url),
            ("user", userSettings.DisplayName)));

        Response<TopArtistList> artists;

        if (!timeSettings.UsePlays && timeSettings.TimePeriod != TimePeriod.AllTime)
        {
            artists = await dataSourceFactory.GetTopArtistsAsync(userSettings.UserNameLastFm,
                timeSettings, 1000);

            if (!artists.Success || artists.Content == null)
            {
                response.Embed.ErrorResponse(artists.Error, artists.Message, "countrychart", context.Localizer, context.DiscordUser);
                response.CommandResponse = CommandResponse.LastFmError;
                response.ResponseType = ResponseType.Embed;
                response.WithLastFmErrorGraph(artists.Error);
                return response;
            }
        }
        else if (timeSettings.TimePeriod == TimePeriod.AllTime)
        {
            artists = new Response<TopArtistList>
            {
                Content = new TopArtistList
                {
                    TopArtists = await artistsService.GetUserAllTimeTopArtists(userSettings.UserId, true)
                }
            };
        }
        else
        {
            artists = new Response<TopArtistList>
            {
                Content = await playService.GetUserTopArtists(userSettings.UserId,
                    timeSettings.PlayDays.GetValueOrDefault())
            };
        }

        if (artists.Content.TopArtists == null || artists.Content.TopArtists.Count == 0)
        {
            response.Embed.WithDescription(context.Localize("errors.notEnoughTopArtists"));
            response.Embed.WithColor(DiscordConstants.WarningColorOrange);
            response.CommandResponse = CommandResponse.NoScrobbles;
            response.ResponseType = ResponseType.Embed;
            return response;
        }

        var countries = await countryService.GetTopCountriesForTopArtists(artists.Content.TopArtists, true);

        using var image = await puppeteerService.GetWorldArtistMap(countries, theme);
        var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        response.Stream = encoded.AsStream(true);
        response.FileName = "artist-map.png";

        response.ComponentsContainer.AddComponent(new TextDisplayProperties($"**{embedTitle}**"));

        var mediaGallery =
            new MediaGalleryItemProperties(new ComponentMediaProperties($"attachment://{response.FileName}"));

        response.ComponentsContainer.AddComponent(new MediaGalleryProperties
        {
            mediaGallery
        });

        var themeMenu = new StringMenuProperties(InteractionConstants.CountryChartTheme)
            .WithPlaceholder(context.Localize("country.changeMapTheme"))
            .WithMinValues(1)
            .WithMaxValues(1);

        foreach (var themeOption in Enum.GetValues<CountryChartTheme>())
        {
            var value =
                $"{Enum.GetName(themeOption)}-{userSettings.DiscordUserId}-{context.ContextUser.DiscordUserId}-{timeSettings.Description}";

            themeMenu.AddOptions(new StringMenuSelectOptionProperties(themeOption.ToString(), value)
            {
                Default = themeOption == theme
            });
        }

        response.ComponentsContainer.AddComponent(themeMenu);
        response.ResponseType = ResponseType.ComponentsV2;
        response.ComponentsContainer.WithAccentColor(DiscordConstants.LastFmColorRed);

        return response;
    }

    private async Task<(CountryInfo Country, string ArtistName)> ResolveCountryOrRespond(
        ContextModel context,
        string countryOptions,
        ResponseModel response,
        string exampleCommand)
    {
        if (string.IsNullOrWhiteSpace(countryOptions))
        {
            var recentTracks = await dataSourceFactory.GetRecentTracksAsync(context.ContextUser.UserNameLastFM, 1,
                true, context.ContextUser.SessionKeyLastFm);

            if (GenericEmbedService.RecentScrobbleCallFailed(recentTracks))
            {
                var failedResponse = GenericEmbedService.RecentScrobbleCallFailedResponse(recentTracks,
                    context.ContextUser.UserNameLastFM, context.Localizer);
                response.Embed = failedResponse.Embed;
                response.CommandResponse = failedResponse.CommandResponse;
                response.ResponseType = ResponseType.Embed;
                return (null, null);
            }

            var artistName = recentTracks.Content.RecentTracks.First().ArtistName;

            var artist = await artistsService.GetArtistFromDatabase(artistName, requireSpotify: false);
            if (artist?.CountryCode == null)
            {
                var artistCall = await dataSourceFactory.GetArtistInfoAsync(artistName, context.ContextUser.UserNameLastFM);
                if (artistCall.Success)
                {
                    artist = await musicDataFactory.GetOrStoreArtistAsync(artistCall.Content);
                }
            }

            if (artist?.CountryCode == null)
            {
                response.Embed.WithDescription(context.Localize("country.noRegisteredCountry",
                    ("command", exampleCommand)));
                response.CommandResponse = CommandResponse.NotFound;
                response.ResponseType = ResponseType.Embed;
                return (null, null);
            }

            var resolvedCountry = countryService.GetValidCountry(artist.CountryCode);
            if (resolvedCountry == null)
            {
                response.Embed.WithDescription(context.Localize("country.unresolvableCountryCode",
                    ("artist", StringExtensions.Sanitize(artist.Name)),
                    ("code", StringExtensions.Sanitize(artist.CountryCode))));
                response.CommandResponse = CommandResponse.NotFound;
                response.ResponseType = ResponseType.Embed;
                return (null, null);
            }

            return (resolvedCountry, artist.Name);
        }

        var country = countryService.GetValidCountry(countryOptions);
        if (country != null)
        {
            return (country, null);
        }

        var searchedArtist = await artistsService.GetArtistFromDatabase(countryOptions, requireSpotify: false);
        if (searchedArtist is { CountryCode: null })
        {
            var artistCall = await dataSourceFactory.GetArtistInfoAsync(searchedArtist.Name, context.ContextUser.UserNameLastFM);
            if (artistCall.Success)
            {
                searchedArtist = await musicDataFactory.GetOrStoreArtistAsync(artistCall.Content);
            }
        }

        if (searchedArtist?.CountryCode == null)
        {
            response.Embed.WithDescription(
                searchedArtist == null
                    ? context.Localize("country.artistOrCountryNotFound")
                    : context.Localize("country.artistNoCountry",
                        ("artist", StringExtensions.Sanitize(searchedArtist.Name))));
            response.CommandResponse = CommandResponse.NotFound;
            response.ResponseType = ResponseType.Embed;
            return (null, null);
        }

        country = countryService.GetValidCountry(searchedArtist.CountryCode);
        if (country == null)
        {
            response.Embed.WithDescription(context.Localize("country.unresolvableCountryCode",
                ("artist", StringExtensions.Sanitize(searchedArtist.Name)),
                ("code", StringExtensions.Sanitize(searchedArtist.CountryCode))));
            response.CommandResponse = CommandResponse.NotFound;
            response.ResponseType = ResponseType.Embed;
            return (null, null);
        }

        return (country, searchedArtist.Name);
    }

    public async Task<ResponseModel> WhoKnowsCountryAsync(
        ContextModel context,
        WhoKnowsResponseMode mode,
        string countryValues)
    {
        var response = new ResponseModel
        {
            ResponseType = ResponseType.ComponentsV2
        };

        var (country, artistName) = await ResolveCountryOrRespond(context, countryValues, response,
            $"{context.Prefix}wkcountry Netherlands");

        if (country == null)
        {
            return response;
        }

        var guild = await guildService.GetGuildForWhoKnows(context.DiscordGuild.Id);
        var guildUsers = await guildService.GetGuildUsers(context.DiscordGuild.Id);

        var usersWithCountry = await countryService.GetGuildUsersForCountry(guild.GuildId, country.Code, guildUsers);

        var discordGuildUser = await context.DiscordGuild.GetCachedGuildUserAsync(context.ContextUser.DiscordUserId);
        var currentUser =
            await indexService.GetOrAddUserToGuild(guildUsers, guild, discordGuildUser, context.ContextUser);
        await indexService.UpdateGuildUser(guildUsers, discordGuildUser, currentUser.UserId, guild);

        var (filterStats, filteredUsersWithCountry) =
            WhoKnowsService.FilterWhoKnowsObjects(usersWithCountry, guildUsers, guild, context.ContextUser.UserId);

        var title = $":flag_{country.Code.ToLower()}: {country.Name} in {context.DiscordGuild.Name}";

        var footer = new StringBuilder();

        var rnd = new Random();
        var lastIndex = await guildService.GetGuildIndexTimestampAsync(context.DiscordGuild);
        if (rnd.Next(0, 10) == 1 && lastIndex < DateTime.UtcNow.AddDays(-180))
        {
            footer.AppendLine(context.Localize("shared.whoknows.missingMembers", ("command", $"{context.Prefix}refreshmembers")));
        }

        if (filteredUsersWithCountry.Count > 1)
        {
            var serverListeners = filteredUsersWithCountry.Count;
            var serverPlaycount = filteredUsersWithCountry.Sum(a => a.Playcount);
            var avgServerPlaycount = filteredUsersWithCountry.Average(a => a.Playcount);

            footer.AppendLine(context.Localize("country.whoknows.serverStats",
                ("listeners", context.LocalizeCount("shared.listeners", serverListeners)),
                ("plays", context.LocalizeCount("shared.plays", serverPlaycount)),
                ("avg", ((int)avgServerPlaycount).Format(context.NumberFormat))));
        }

        var filterDescription = filterStats.GetFullDescription(context.Localizer);
        if (filterDescription != null)
        {
            footer.AppendLine(filterDescription);
        }

        if (artistName != null)
        {
            footer.AppendLine(context.Localize("country.whoknows.countryOfArtist",
                ("artist", StringExtensions.Sanitize(artistName))));
        }

        footer.AppendLine(context.Localize("country.source"));

        var closeFriendUserIds = await friendsService.GetCloseFriendUserIdsAsync(context.ContextUser);

        if (mode == WhoKnowsResponseMode.Pagination)
        {
            var paginator = WhoKnowsService.CreateWhoKnowsPaginator(filteredUsersWithCountry,
                context.ContextUser.UserId, PrivacyLevel.Server, context.Localizer,
                title, footer.ToString(), closeFriendUserIds: closeFriendUserIds);

            response.ResponseType = ResponseType.Paginator;
            response.ComponentPaginator = paginator;
            return response;
        }

        var serverUsers =
            WhoKnowsService.WhoKnowsListToString(filteredUsersWithCountry, context.ContextUser.UserId,
                PrivacyLevel.Server, context.Localizer, doNotLinkEmojis: true, closeFriendUserIds: closeFriendUserIds);
        if (filteredUsersWithCountry.Count == 0)
        {
            serverUsers = context.Localize("country.whoknows.nobodyInServer");
        }

        response.ComponentsContainer.WithTextDisplay($"### {title}");
        response.ComponentsContainer.WithSeparator();
        response.ComponentsContainer.WithTextDisplay(serverUsers);

        var footerText = footer.ToString().TrimEnd();
        if (!string.IsNullOrWhiteSpace(footerText))
        {
            response.ComponentsContainer.WithSeparator();
            var footerLines = string.Join("\n", footerText.Split('\n').Select(l => $"-# {l}"));
            response.ComponentsContainer.WithTextDisplay(footerLines);
        }

        return response;
    }
}

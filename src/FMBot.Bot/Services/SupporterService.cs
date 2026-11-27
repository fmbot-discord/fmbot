using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Dapper;
using FMBot.Bot.Extensions;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Domain;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using FMBot.Persistence.EntityFrameWork;
using FMBot.Subscriptions.Models;
using FMBot.Subscriptions.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NetCord;
using NetCord.Gateway;
using NetCord.Rest;
using Npgsql;
using Serilog;
using FMBot.Bot.Services.Guild;
using Web.InternalApi;
using StringExtensions = FMBot.Bot.Extensions.StringExtensions;
using User = FMBot.Persistence.Domain.Models.User;

namespace FMBot.Bot.Services;

public class SupporterService
{
    private const ulong PremiumGuildPurchaserRoleId = 1529872875366912130;

    private readonly IDbContextFactory<FMBotDbContext> _contextFactory;
    private readonly OpenCollectiveService _openCollectiveService;
    private readonly DiscordSkuService _discordSkuService;
    private readonly BotSettings _botSettings;
    private readonly IMemoryCache _cache;
    private readonly IndexService _indexService;
    private readonly ShardedGatewayClient _client;
    private readonly SupporterLinkService.SupporterLinkServiceClient _supporterLinkService;
    private readonly UserService _userService;

    public SupporterService(IDbContextFactory<FMBotDbContext> contextFactory,
        OpenCollectiveService openCollectiveService,
        IOptions<BotSettings> botSettings,
        IMemoryCache cache,
        IndexService indexService,
        DiscordSkuService discordSkuService,
        ShardedGatewayClient client,
        SupporterLinkService.SupporterLinkServiceClient supporterLinkService,
        UserService userService)
    {
        this._contextFactory = contextFactory;
        this._openCollectiveService = openCollectiveService;
        this._cache = cache;
        this._indexService = indexService;
        this._discordSkuService = discordSkuService;
        this._client = client;
        this._supporterLinkService = supporterLinkService;
        this._userService = userService;
        this._botSettings = botSettings.Value;
    }

    public async Task<string> GetRandomSupporter(NetCord.Gateway.Guild guild, UserType userUserType)
    {
        if (guild == null)
        {
            return null;
        }

        if (userUserType != UserType.User)
        {
            return null;
        }

        if (PublicProperties.PremiumServers.ContainsKey(guild.Id))
        {
            return null;
        }

        if (this._cache.TryGetValue(GetGuildPromoCacheKey(guild.Id), out _))
        {
            return null;
        }

        var rnd = new Random();
        var randomHintNumber = rnd.Next(0, Constants.SupporterMessageChance);

        if (randomHintNumber == 1)
        {
            await using var db = await this._contextFactory.CreateDbContextAsync();
            var supporters = db.Supporters
                .AsQueryable()
                .Where(w => w.SupporterMessagesEnabled &&
                            w.Name != null &&
                            w.Name != "Incognito" &&
                            w.Name != "Guest")
                .ToList();

            if (!supporters.Any())
            {
                return null;
            }

            var rand = new Random();
            var randomSupporter = supporters[rand.Next(supporters.Count())];

            SetGuildSupporterPromoCache(guild.Id);

            return randomSupporter.Name;
        }

        return null;
    }

    public static ActionRowProperties[] BuildCheckoutComponents(string label, string url, StringBuilder description)
    {
        if (url.Length <= 512)
        {
            return [new ActionRowProperties().WithButton(label, url: url)];
        }

        description.AppendLine();
        description.AppendLine($"**[{label}]({url})** ↗");
        return [];
    }

    public static bool IsSupporter(UserType? userType)
    {
        return Core.SupporterRules.IsSupporter(userType);
    }

    public bool ShowSupporterPromotionalMessage(UserType userType, ulong? guildId)
    {
        if (IsSupporter(userType))
        {
            return false;
        }

        if (guildId != null)
        {
            if (this._cache.TryGetValue(GetGuildPromoCacheKey(guildId), out _))
            {
                return false;
            }
        }

        return true;
    }

    public async Task SendSupporterWelcomeMessage(NetCord.User discordUser, Supporter supporter,
        bool reactivation = false, bool isGifted = false, StripeSupporter stripeSupporter = null)
    {
        var container = new ComponentContainerProperties
        {
            AccentColor = DiscordConstants.InformationColorBlue
        };

        var intro = new StringBuilder();
        if (isGifted)
        {
            intro.AppendLine("## 🎁 You've received .fmbot supporter as a gift!");
            intro.Append(stripeSupporter?.DateEnding != null
                ? $"You have full access to all supporter features until <t:{((DateTimeOffset)stripeSupporter.DateEnding).ToUnixTimeSeconds()}:D>."
                : "You now have access to all .fmbot supporter features.");
        }
        else
        {
            intro.AppendLine("## ⭐ Thank you for getting .fmbot supporter!");
            var lifetime = supporter is
            {
                SubscriptionType: SubscriptionType.LifetimeOpenCollective or SubscriptionType.LifetimeStripeManual
            };
            intro.Append(lifetime
                ? "Your purchase keeps the bot running and helps us keep improving it."
                : "Your subscription keeps the bot running and helps us keep improving it.");
        }

        container.AddComponent(new TextDisplayProperties(intro.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var importing = new StringBuilder();
        importing.AppendLine($"### {EmojiProperties.Custom(DiscordConstants.Imports).ToDiscordString("imports")} Use your Spotify and Apple Music history");
        importing.AppendLine("- `/import spotify` — Import your full Spotify History");
        importing.AppendLine("- `/import applemusic` — Import your full Apple Music History");
        importing.AppendLine("- `/import manage` — Configure your imports and how they're used");
        importing.AppendLine("- `/import modify` — Edit and delete artists, albums and tracks in your imports");
        container.AddComponent(new TextDisplayProperties(importing.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var expandedCommands = new StringBuilder();
        expandedCommands.AppendLine("### 📈 Expanded commands with more statistics");
        expandedCommands.AppendLine("- `.artist`, `.album`, `.track` and `.profile` — See visual graphs and see listening time");
        expandedCommands.AppendLine("- `.artistplays`, `.albumplays`, `.trackplays` & `.plays` — See visual graphs");
        expandedCommands.AppendLine("- `.overview` & `.recent` — See your lifetime listening history");
        expandedCommands.AppendLine("- `.artistalbums` & `.artisttracks` — See all results, even outside of your top 5000/6000");
        expandedCommands.AppendLine("- `.lyrics` — View lyrics for a track");
        container.AddComponent(new TextDisplayProperties(expandedCommands.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var customization = new StringBuilder();
        customization.AppendLine($"### {EmojiProperties.Custom(DiscordConstants.Shortcut).ToDiscordString("shortcuts")} More customization");
        customization.AppendLine("- `.friends` — Add close friends that'll always be visible in WhoKnows regardless of their position");
        customization.AppendLine($"- `.shortcuts` — Configure shortcuts to easily access your favorite text commands");
        customization.AppendLine($"- `/mode` — Expand your `fm` footer with more and exclusive customization");
        customization.AppendLine($"- `.userreactions` — Set your own emote reactions used globally");
        container.AddComponent(new TextDisplayProperties(customization.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var higherLimits = new StringBuilder();
        higherLimits.AppendLine("### 🎮 Higher limits");
        higherLimits.AppendLine("- `.jumble` / `.j` — Play unlimited Jumble games");
        higherLimits.AppendLine("- `.pixel` / `.px` — Play unlimited Pixel Jumble games");
        higherLimits.AppendLine("- `.judge` — Higher usage limit and better quality output");
        container.AddComponent(new TextDisplayProperties(higherLimits.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var backInTime = new StringBuilder();
        backInTime.AppendLine("### <:discoveries:1145740579284713512> Go back in time");
        backInTime.AppendLine("- `.discoveries` & `.gaps` — View your recently (re-)discovered artists");
        backInTime.AppendLine("- `.discoverydate` / `.dd` — View when you discovered an artist, album, and track");
        backInTime.AppendLine("- `.last` — View when you last listened to an artist, album, and track");
        backInTime.AppendLine("- `.streaks` — Restore past streaks from your lifetime listening history");
        backInTime.AppendLine("- `.artist`, `.album`, `.track` — See discovery dates");
        container.AddComponent(new TextDisplayProperties(backInTime.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        if (reactivation)
        {
            container.AddComponent(new ComponentSectionProperties(
                new ButtonProperties(InteractionConstants.ImportManage, "Re-enable imports", ButtonStyle.Secondary))
            {
                Components =
                [
                    new TextDisplayProperties(
                        $"{EmojiProperties.Custom(DiscordConstants.Imports).ToDiscordString("imports")} Welcome back! Use the button to re-activate the import service if you've used it before.")
                ]
            });
        }
        else
        {
            var highlightImport = stripeSupporter?.PurchaseSource?.Contains("import") == true;
            var highlightFmMode = stripeSupporter?.PurchaseSource?.Contains("fmmode") == true ||
                                  stripeSupporter?.PurchaseSource?.Contains("fm-buttons") == true||
                                  stripeSupporter?.PurchaseSource?.Contains("fm-accentcolor") == true;
            var highlightShortcut = stripeSupporter?.PurchaseSource?.Contains("shortcut") == true;
            var highlightFriend = stripeSupporter?.PurchaseSource?.Contains("friend") == true;
            container.AddComponent(new ActionRowProperties()
                .AddComponents(new ButtonProperties(
                    InteractionConstants.ImportInstructionsPickSource, "Import your history",
                    highlightImport ? ButtonStyle.Primary : ButtonStyle.Secondary))
                .AddComponents(new ButtonProperties(
                    InteractionConstants.FmCommand.FmModeChange, "Customize .fm",
                    highlightFmMode ? ButtonStyle.Primary : ButtonStyle.Secondary))
                .AddComponents(new ButtonProperties(
                    InteractionConstants.Shortcuts.ViewAll, "Shortcuts",
                    highlightShortcut ? ButtonStyle.Primary : ButtonStyle.Secondary))
                .AddComponents(new ButtonProperties(
                    InteractionConstants.Friends.Overview, "Friends",
                    highlightFriend ? ButtonStyle.Primary : ButtonStyle.Secondary))
                .AddComponents(new LinkButtonProperties(
                    $"https://discord.gg/fmbot", "Support")));
        }

        var dmChannel = await this._userService.GetDmChannel(discordUser);
        await dmChannel.SendMessageAsync(new MessageProperties
        {
            Components = [container],
            Flags = MessageFlags.IsComponentsV2,
            AllowedMentions = AllowedMentionsProperties.None
        });

        Log.Information(
            "Sent supporter welcome DM to {discordUserId} - reactivation {reactivation} - gifted {isGifted} - source {source}",
            discordUser.Id, reactivation, isGifted, stripeSupporter?.PurchaseSource);
    }

    private async Task SendGiftPurchaserThankYouMessage(NetCord.User purchaserUser,
        StripeSupporter stripeSupporter)
    {
        try
        {
            var thankYouEmbed = new EmbedProperties();
            thankYouEmbed.WithColor(DiscordConstants.SuccessColorGreen);
            thankYouEmbed.WithAuthor("🎁 Thank you for gifting .fmbot supporter!");

            var thankYouMessage = new StringBuilder();
            thankYouMessage.AppendLine("Your gift has been successfully delivered!");
            thankYouMessage.AppendLine();
            thankYouMessage.AppendLine($"**Recipient**: {stripeSupporter.GiftReceiverLastFmUserName}");
            if (stripeSupporter.DateEnding != null)
            {
                thankYouMessage.AppendLine(
                    $"**Gift expires**: <t:{((DateTimeOffset)stripeSupporter.DateEnding).ToUnixTimeSeconds()}:D>");
            }

            thankYouMessage.AppendLine();
            thankYouMessage.AppendLine("Thank you for supporting both the recipient and .fmbot!");

            thankYouEmbed.WithDescription(thankYouMessage.ToString());

            var dmChannel = await this._userService.GetDmChannel(purchaserUser);
            await dmChannel.SendMessageAsync(new MessageProperties
            {
                Embeds = [thankYouEmbed]
            });
        }
        catch (Exception e)
        {
            Log.Information(e, "SupporterService: Error while sending gift purchaser thank you message to {discordUserId}",
                purchaserUser.Id);
        }
    }

    public async Task SendSupporterGoodbyeMessage(NetCord.User discordUser, bool hadImported = false)
    {
        try
        {
            var container = new ComponentContainerProperties
            {
                AccentColor = DiscordConstants.InformationColorBlue
            };

            var intro = new StringBuilder();
            intro.AppendLine("### ⭐ .fmbot supporter expired");
            intro.AppendLine("Your .fmbot supporter has ended. Thanks for supporting the bot and helping keep it running.");
            intro.AppendLine();
            intro.Append("Have any feedback? Feel free to open a thread in #help on [our server](https://discord.gg/fmbot).");
            container.AddComponent(new TextDisplayProperties(intro.ToString()));

            if (hadImported)
            {
                container.AddComponent(new ComponentSeparatorProperties());
                var imports = new StringBuilder();
                imports.AppendLine($"### {EmojiProperties.Custom(DiscordConstants.Imports).ToDiscordString("imports")} Importing service deactivated");
                imports.Append("The importing service is no longer active, so the bot will now only use your Last.fm stats without imported .fmbot data. Your imports are, however, saved and will be available again if you resubscribe in the future.");
                container.AddComponent(new TextDisplayProperties(imports.ToString()));
            }

            container.AddComponent(new ComponentSeparatorProperties());
            var yearly = new StringBuilder();
            yearly.AppendLine("### 🏷️ Save 50% with yearly");
            yearly.Append("Resubscribe on the yearly plan and save 50% compared to paying monthly.");
            container.AddComponent(new TextDisplayProperties(yearly.ToString()));

            container.AddComponent(new ComponentSeparatorProperties());
            container.AddComponent(new ActionRowProperties()
                .AddComponents(new ButtonProperties(
                    InteractionConstants.SupporterLinks.GeneratePurchaseButtons(source: "goodbye-resubscribe"),
                    "Resubscribe", ButtonStyle.Primary))
                .AddComponents(new LinkButtonProperties(
                    "https://discord.gg/fmbot", "Support server")));

            var dmChannel = await this._userService.GetDmChannel(discordUser);
            await dmChannel.SendMessageAsync(new MessageProperties
            {
                Components = [container],
                Flags = MessageFlags.IsComponentsV2,
                AllowedMentions = AllowedMentionsProperties.None
            });
        }
        catch (Exception e)
        {
            Log.Information(e, "SupporterService: Error while sending goodbye message to {discordUserId}",
                discordUser.Id);
        }
    }

    private enum UpdatePromoButton
    {
        None,
        Supporter,
        PremiumServer
    }

    private record UpdatePromo(
        string Id,
        double Weight,
        UpdatePromoButton Button,
        Func<UpdatePromoContext, bool> Eligible,
        Func<UpdatePromoContext, string> Message);

    private class UpdatePromoProbe
    {
        public string[] UsedCommands { get; set; }
        public bool RecentPlaysCommand { get; set; }
        public bool HasFriends { get; set; }
        public bool HasCloseFriends { get; set; }
        public bool HasShortcuts { get; set; }
        public bool HasDiscogs { get; set; }
        public long? FooterOptions { get; set; }
        public DateTime? SupporterLapsed { get; set; }
    }

    private class UpdatePromoContext(ContextModel context, UpdatePromoProbe probe)
    {
        public ContextModel Context => context;
        public User User => context.ContextUser;
        public UpdatePromoProbe Probe => probe;
        public bool Supporter => IsSupporter(context.ContextUser.UserType);
        public bool TextCommand => !context.SlashCommand;
        public bool InGuild => context.DiscordGuild != null;

        public bool InPremiumGuild =>
            context.DiscordGuild != null && PublicProperties.PremiumServers.ContainsKey(context.DiscordGuild.Id);

        public bool DefaultFooter =>
            (probe.FooterOptions ?? (long)FmFooterOption.TotalScrobbles) == (long)FmFooterOption.TotalScrobbles;

        public bool WinBack => probe.SupporterLapsed < DateTime.UtcNow.AddDays(-14) &&
                               probe.SupporterLapsed > DateTime.UtcNow.AddMonths(-12);

        public bool NeverUsed(string commandName) => !probe.UsedCommands.Contains(commandName);

        public string Command(string text, string slash = null) =>
            context.SlashCommand ? $"/{slash ?? text}" : $"{context.Prefix}{text}";
    }

    private static readonly UpdatePromo[] UpdatePromos =
    [
        new("insights", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.insights")),
        new("fmfooter", 2, UpdatePromoButton.Supporter,
            c => !c.Supporter && !c.DefaultFooter,
            c => c.Context.Localize("update.promo.fmFooter", ("command", c.Command("fm")))),
        new("improvedjudge", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.improvedJudge", ("command", c.Command("judge")))),
        new("spotifyimport", 4, UpdatePromoButton.Supporter,
            c => !c.Supporter && c.User.TotalPlaycount < 100000,
            c => c.Context.Localize("update.promo.spotifyImport", ("emote", "<:spotify:882221219334725662>"))),
        new("applemusicimport", 3, UpdatePromoButton.Supporter,
            c => !c.Supporter && c.User.TotalPlaycount < 100000,
            c => c.Context.Localize("update.promo.appleMusicImport", ("emote", "<:apple_music:1218182727149420544>"))),
        new("importgaps", 3, UpdatePromoButton.Supporter,
            c => !c.Supporter && c.User.TotalPlaycount >= 100000,
            c => c.Context.Localize("update.promo.importGaps",
                ("emote", EmojiProperties.Custom(DiscordConstants.Imports).ToDiscordString("imports")))),
        new("discoveries", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.discoveries",
                ("emote", EmojiProperties.Custom(DiscordConstants.Discoveries).ToDiscordString("discoveries")))),
        new("userreactions", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.userReactions", ("emote", "<:1_to_5_up:912085138232442920>"),
                ("command", c.Command("fm")))),
        new("gaps", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.gaps",
                ("emote", EmojiProperties.Custom(DiscordConstants.Discoveries).ToDiscordString("discoveries")))),
        new("discoverydate", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.discoveryDate",
                ("emote", EmojiProperties.Custom(DiscordConstants.Discoveries).ToDiscordString("discoveries")),
                ("command", c.Command("discoverydate")))),
        new("lastlistened", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.lastListened", ("command", c.Command("lastlistened")))),
        new("recent", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.recent", ("command", c.Command("recent")))),
        new("overview", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.overview", ("command", c.Command("overview")))),
        new("graphs", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.graphs", ("command", c.Command("artist")),
                ("example", c.Command("plays")))),
        new("lyrics", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter && !c.InPremiumGuild,
            c => c.Context.Localize("update.promo.lyrics", ("command", c.Command("lyrics")))),
        new("usershortcuts", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.userShortcuts",
                ("emote", EmojiProperties.Custom(DiscordConstants.Shortcut).ToDiscordString("shortcut")))),
        new("closefriends", 2, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.closeFriends", ("command", c.Command("friendsfm")))),
        new("artistmilestones", 1, UpdatePromoButton.Supporter,
            c => !c.Supporter,
            c => c.Context.Localize("update.promo.artistMilestones", ("command", c.Command("ams", "milestone artist:")))),
        new("winback", 4, UpdatePromoButton.Supporter,
            c => !c.Supporter && c.WinBack,
            c => c.Context.Localize("update.promo.winBack")),

        new("premiumserver-crownseeder", 1, UpdatePromoButton.PremiumServer,
            c => c.InGuild && !c.InPremiumGuild,
            c => c.Context.Localize("update.promo.premiumCrownSeeder")),
        new("premiumserver-recaps", 1, UpdatePromoButton.PremiumServer,
            c => c.InGuild && !c.InPremiumGuild,
            c => c.Context.Localize("update.promo.premiumRecaps")),
        new("premiumserver-branding", 1, UpdatePromoButton.PremiumServer,
            c => c.InGuild && !c.InPremiumGuild,
            c => c.Context.Localize("update.promo.premiumBranding")),
        new("premiumserver-perks", 1, UpdatePromoButton.PremiumServer,
            c => c.InGuild && !c.InPremiumGuild,
            c => c.Context.Localize("update.promo.premiumPerks", ("command", c.Command("lyrics")))),

        new("perk-footer", 1, UpdatePromoButton.None,
            c => c.Supporter && c.DefaultFooter,
            c => c.Context.Localize("update.promo.perkFooter", ("command", c.Command("fm")))),
        new("perk-spotifyimport", 1, UpdatePromoButton.None,
            c => c.Supporter && c.User.DataSource == DataSource.LastFm,
            c => c.Context.Localize("update.promo.perkSpotifyImport", ("emote", "<:spotify:882221219334725662>"))),
        new("perk-applemusicimport", 1, UpdatePromoButton.None,
            c => c.Supporter && c.User.DataSource == DataSource.LastFm,
            c => c.Context.Localize("update.promo.perkAppleMusicImport", ("emote", "<:apple_music:1218182727149420544>"))),
        new("perk-userreactions", 1, UpdatePromoButton.None,
            c => c.Supporter && c.TextCommand && (c.User.EmoteReactions == null || c.User.EmoteReactions.Length == 0),
            c => c.Context.Localize("update.promo.perkUserReactions", ("command", c.Command("userreactions")))),
        new("perk-discoverydate", 1, UpdatePromoButton.None,
            c => c.Supporter && c.NeverUsed("discoverydate"),
            c => c.Context.Localize("update.promo.perkDiscoveryDate",
                ("emote", EmojiProperties.Custom(DiscordConstants.Discoveries).ToDiscordString("discoveries")),
                ("command", c.Command("discoverydate")))),
        new("perk-gift", 1, UpdatePromoButton.None,
            c => c.Supporter,
            c => c.Context.Localize("update.promo.perkGift")),
        new("perk-artistmilestones", 1, UpdatePromoButton.None,
            c => c.Supporter,
            c => c.Context.Localize("update.promo.perkArtistMilestones", ("command", c.Command("ams", "milestone artist:")))),
        new("perk-lyrics", 3, UpdatePromoButton.None,
            c => c.Supporter && c.NeverUsed("lyrics"),
            c => c.Context.Localize("update.promo.perkLyrics", ("command", c.Command("lyrics")))),
        new("perk-discoveries", 1, UpdatePromoButton.None,
            c => c.Supporter && c.NeverUsed("discoveries"),
            c => c.Context.Localize("update.promo.perkDiscoveries",
                ("emote", EmojiProperties.Custom(DiscordConstants.Discoveries).ToDiscordString("discoveries")),
                ("command", c.Command("discoveries")))),
        new("perk-lastlistened", 1, UpdatePromoButton.None,
            c => c.Supporter && c.NeverUsed("lastlistened"),
            c => c.Context.Localize("update.promo.perkLastListened", ("command", c.Command("lastlistened")))),
        new("perk-closefriends", 1, UpdatePromoButton.None,
            c => c.Supporter && c.Probe.HasFriends && !c.Probe.HasCloseFriends,
            c => c.Context.Localize("update.promo.perkCloseFriends", ("command", c.Command("friendsfm")))),
        new("perk-shortcuts", 1, UpdatePromoButton.None,
            c => c.Supporter && c.TextCommand && !c.Probe.HasShortcuts,
            c => c.Context.Localize("update.promo.perkShortcuts",
                ("emote", EmojiProperties.Custom(DiscordConstants.Shortcut).ToDiscordString("shortcut")),
                ("command", c.Command("shortcuts")))),
        new("perk-streaks", 1, UpdatePromoButton.None,
            c => c.Supporter && c.NeverUsed("streaks"),
            c => c.Context.Localize("update.promo.perkStreaks", ("command", c.Command("streaks")))),

        new("tip-discogs", 1, UpdatePromoButton.None,
            c => !c.Probe.HasDiscogs,
            c => c.Context.Localize("update.promo.discogs", ("emote", "<:vinyl:1043644602969763861>"),
                ("command", c.Command("discogs")))),
        new("tip-fmmode", 2, UpdatePromoButton.None,
            c => !c.Supporter && c.DefaultFooter,
            c => c.Context.Localize("update.promo.fmMode", ("command", c.Command("fm")))),
        new("tip-jumble", 1, UpdatePromoButton.None,
            c => c.TextCommand && c.InGuild && c.NeverUsed("jumble"),
            c => c.Context.Localize("update.promo.jumble", ("command", c.Command("jumble")))),
        new("tip-pixel", 1, UpdatePromoButton.None,
            c => c.TextCommand && c.InGuild && c.NeverUsed("pixel"),
            c => c.Context.Localize("update.promo.pixel", ("command", c.Command("pixel")))),
        new("tip-userapp", 1, UpdatePromoButton.None,
            c => c.InGuild,
            c => c.Context.Localize("update.promo.userApp",
                ("url", "https://discord.com/oauth2/authorize?client_id=356268235697553409&scope=applications.commands&integration_type=1"))),
        new("tip-recap", 1, UpdatePromoButton.None,
            c => c.NeverUsed("recap"),
            c => c.Context.Localize("update.promo.recap", ("command", c.Command("recap")))),
        new("tip-numberformat", 1, UpdatePromoButton.None,
            c => c.User.NumberFormat == null,
            c => c.Context.Localize("update.promo.numberFormat")),
        new("tip-timezone", 1, UpdatePromoButton.None,
            c => c.User.TimeZone == null,
            c => c.Context.Localize("update.promo.timezone")),
        new("tip-responsemode", 1, UpdatePromoButton.None,
            c => c.User.Mode == null && c.User.WhoKnowsMode == null,
            c => c.Context.Localize("update.promo.responseMode")),
        new("tip-featured", 1, UpdatePromoButton.None,
            c => c.TextCommand && c.NeverUsed("featured"),
            c => c.Context.Localize("update.promo.featured", ("command", c.Command("featured")),
                ("example", c.Command("wk featured")))),
        new("tip-replycontext", 1, UpdatePromoButton.None,
            c => c.TextCommand,
            c => c.Context.Localize("update.promo.replyContext")),
        new("tip-coverrandom", 1, UpdatePromoButton.None,
            c => c.TextCommand,
            c => c.Context.Localize("update.promo.coverRandom", ("example", c.Command("cover random")))),
        new("tip-milestonerandom", 1, UpdatePromoButton.None,
            c => c.TextCommand,
            c => c.Context.Localize("update.promo.milestoneRandom", ("example", c.Command("milestone random")))),
        new("tip-timeframes", 1, UpdatePromoButton.None,
            _ => true,
            c => c.Context.Localize("update.promo.timeframes")),
        new("tip-deleteresponse", 1, UpdatePromoButton.None,
            _ => true,
            c => c.Context.Localize("update.promo.deleteResponse")),
        new("tip-commandsupdate", 1, UpdatePromoButton.None,
            _ => true,
            c => c.Context.Localize("update.promo.commandsUpdate")),
        new("tip-autoupdate", 1, UpdatePromoButton.None,
            _ => true,
            c => c.Context.Localize("update.promo.autoUpdate")),
        new("tip-airfryer", 0.01, UpdatePromoButton.None,
            _ => true,
            c => c.Context.Localize("update.promo.airfryer", ("emote", "<:airfryer:924432772087562280>"))),
        new("tip-remote", 1, UpdatePromoButton.None,
            c => c.NeverUsed("remote"),
            c => c.Context.Localize("update.promo.remote", ("emote", "<:spotify:882221219334725662>"),
                ("command", c.Command("rc", "remote")))),
        new("tip-queue", 1, UpdatePromoButton.None,
            c => c.NeverUsed("queue"),
            c => c.Context.Localize("update.promo.queue", ("emote", "<:spotify:882221219334725662>"),
                ("command", c.Command("queue")))),
        new("tip-timeperiods", 1, UpdatePromoButton.None,
            c => c.TextCommand && c.Probe.RecentPlaysCommand,
            c => c.Context.Localize("update.promo.timePeriods", ("command", c.Command("ap")))),
        new("tip-friends", 1, UpdatePromoButton.None,
            c => !c.Probe.HasFriends,
            c => c.Context.Localize("update.promo.friends", ("command", c.Command("addfriends", "addfriend")),
                ("example", c.Command("friends", "friendsfm")))),
        new("tip-streak", 1, UpdatePromoButton.None,
            c => c.NeverUsed("streak"),
            c => c.Context.Localize("update.promo.streak", ("command", c.Command("streak")))),
        new("tip-taste", 1, UpdatePromoButton.None,
            c => c.NeverUsed("taste"),
            c => c.Context.Localize("update.promo.taste", ("command", c.Command("taste"))))
    ];

    public async Task<(string message, ButtonProperties button)> GetUpdatePromo(ContextModel context)
    {
        var cacheKey = $"update-promo-{context.ContextUser.UserId}";
        if (this._cache.TryGetValue(cacheKey, out _))
        {
            return (null, null);
        }

        this._cache.Set(cacheKey, true, TimeSpan.FromHours(12));

        if (RandomNumberGenerator.GetInt32(100) >= 65)
        {
            return (null, null);
        }

        var promoContext = new UpdatePromoContext(context, await GetUpdatePromoProbe(context.ContextUser));
        var eligible = UpdatePromos.Where(w => w.Eligible(promoContext)).ToList();
        if (eligible.Count == 0)
        {
            return (null, null);
        }

        var roll = Random.Shared.NextDouble() * eligible.Sum(s => s.Weight);
        var promo = eligible.Last();
        foreach (var candidate in eligible)
        {
            roll -= candidate.Weight;
            if (roll < 0)
            {
                promo = candidate;
                break;
            }
        }

        ButtonProperties button = null;
        if (promo.Button == UpdatePromoButton.Supporter)
        {
            button = new ButtonProperties(
                InteractionConstants.SupporterLinks.GeneratePurchaseButtons(source: $"updatepromo-{promo.Id}"),
                promoContext.Probe.SupporterLapsed.HasValue
                    ? context.Localize("buttons.resubscribe")
                    : context.Localize("buttons.getSupporter"),
                ButtonStyle.Secondary);
        }
        else if (promo.Button == UpdatePromoButton.PremiumServer)
        {
            button = new ButtonProperties($"{InteractionConstants.PremiumServer.GetOverview}:updatepromo-{promo.Id}",
                context.Localize("buttons.premiumServer"), ButtonStyle.Secondary);
        }

        if (button != null)
        {
            SetGuildSupporterPromoCache(context.DiscordGuild?.Id);
        }

        Log.Information("PromoShown: {discordUserId} | {guildId} | {promoId} | {promoLanguage} | {slashCommand}",
            context.DiscordUser.Id, context.DiscordGuild?.Id, promo.Id, context.Localizer.Language,
            context.SlashCommand);

        return (promo.Message(promoContext), button);
    }

    private async Task<UpdatePromoProbe> GetUpdatePromoProbe(User user)
    {
        const string sql = """
                           SELECT
                               ARRAY(SELECT c FROM unnest(@commandNames) c
                                     WHERE EXISTS (SELECT 1 FROM user_interactions ui
                                                   WHERE ui.user_id = @userId AND ui.command_name = c)) AS used_commands,
                               EXISTS (SELECT 1 FROM user_interactions ui
                                       WHERE ui.user_id = @userId
                                         AND ui.command_name IN ('artistplays', 'albumplays', 'trackplays')
                                         AND ui.timestamp > now() - interval '30 days') AS recent_plays_command,
                               EXISTS (SELECT 1 FROM friends f WHERE f.user_id = @userId) AS has_friends,
                               EXISTS (SELECT 1 FROM friends f WHERE f.user_id = @userId AND f.friend_type = 3) AS has_close_friends,
                               EXISTS (SELECT 1 FROM user_shortcuts us WHERE us.user_id = @userId) AS has_shortcuts,
                               EXISTS (SELECT 1 FROM user_discogs d WHERE d.user_id = @userId) AS has_discogs,
                               (SELECT s.footer_options FROM user_fm_settings s WHERE s.user_id = @userId) AS footer_options,
                               (SELECT MAX(GREATEST(s.last_payment, s.modified)) FROM supporters s
                                WHERE s.discord_user_id = @discordUserId AND s.expired = true) AS supporter_lapsed
                           """;

        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        return await connection.QueryFirstAsync<UpdatePromoProbe>(sql, new
        {
            userId = user.UserId,
            discordUserId = (decimal)user.DiscordUserId,
            commandNames = new[]
            {
                "featured", "recap", "jumble", "pixel", "remote", "queue", "streak", "taste", "discoverydate",
                "lyrics", "discoveries", "lastlistened", "streaks"
            }
        });
    }

    private static string GetGuildPromoCacheKey(ulong? guildId = null)
    {
        return $"guild-supporter-promo-{guildId}";
    }

    public void SetGuildSupporterPromoCache(ulong? guildId = null)
    {
        if (guildId != null)
        {
            this._cache.Set(GetGuildPromoCacheKey(guildId), 1, TimeSpan.FromMinutes(5));
        }
    }

    public async Task<Supporter> AddLifetimeSupporter(ulong id, string name, string notes)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == id);

        user.UserType = UserType.Supporter;
        db.Update(user);

        var now = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);

        var supporterToAdd = new Supporter
        {
            Name = name,
            Created = now,
            Modified = now,
            Notes = notes,
            SupporterMessagesEnabled = true,
            VisibleInOverview = true,
            SupporterType = SupporterType.User,
            DiscordUserId = id,
            SubscriptionType = SubscriptionType.LifetimeStripeManual,
            LastPayment = now
        };

        await db.Supporters.AddAsync(supporterToAdd);

        await db.SaveChangesAsync();

        try
        {
            var supporterAuditLogChannel =
                WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

            var embed = new EmbedProperties().WithDescription(
                $"Added lifetime supporter {id} - <@{id}>\n" +
                $"*{notes}*");
            await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to send lifetime supporter audit log for {discordUserId}", id);
        }

        Log.Information("Added lifetime supporter for {discordUserId}", id);

        return supporterToAdd;
    }

    public async Task<Supporter> AddOpenCollectiveSupporter(ulong id, OpenCollectiveUser openCollectiveUser)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == id);

        user.UserType = UserType.Supporter;
        db.Update(user);

        var supporterToAdd = new Supporter
        {
            Name = openCollectiveUser.Name,
            Created = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
            Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
            Notes = "Added through OpenCollective integration",
            SupporterMessagesEnabled = true,
            VisibleInOverview = true,
            SupporterType = SupporterType.User,
            DiscordUserId = id,
            LastPayment = openCollectiveUser.LastPayment,
            SubscriptionType = openCollectiveUser.SubscriptionType,
            OpenCollectiveId = openCollectiveUser.Id
        };

        await db.Supporters.AddAsync(supporterToAdd);

        await db.SaveChangesAsync();

        return supporterToAdd;
    }

    public async Task<Supporter> GetSupporter(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        return await db.Supporters
            .OrderByDescending(o => o.Created)
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);
    }

    public async Task<Supporter> GetSupporterToMove(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        return await db.Supporters
            .OrderBy(o => o.Expired ?? false)
            .ThenByDescending(o => o.Created)
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);
    }

    public async Task<StripeSupporter> GetStripeSupporter(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        return await db.StripeSupporters
            .OrderBy(o => o.EntitlementDeleted)
            .ThenByDescending(o => o.DateStarted)
            .FirstOrDefaultAsync(f =>
                f.PurchaserDiscordUserId == discordUserId && f.Type == StripeSupporterType.Supporter ||
                f.GiftReceiverDiscordUserId == discordUserId && !f.EntitlementDeleted);
    }

    public async Task<(List<(StripeSupporter row, string unlinkedCustomerId)> unlinked, List<StripeSupporter> skipped)>
        UnlinkEndedStripeCustomers(ulong purchaserDiscordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var rows = await db.StripeSupporters
            .Where(w => w.PurchaserDiscordUserId == purchaserDiscordUserId &&
                        w.Type == StripeSupporterType.Supporter &&
                        w.StripeCustomerId != null && w.StripeCustomerId != "")
            .ToListAsync();

        var unlinked = new List<(StripeSupporter row, string unlinkedCustomerId)>();
        var skipped = new List<StripeSupporter>();
        foreach (var row in rows)
        {
            if (!row.EntitlementDeleted || !row.DateEnding.HasValue || row.DateEnding > DateTime.UtcNow)
            {
                skipped.Add(row);
                continue;
            }

            Log.Information("Unlinking Stripe customer {customerId} from stripe supporter {id} - Discord {discordUserId}",
                row.StripeCustomerId, row.Id, purchaserDiscordUserId);

            unlinked.Add((row, row.StripeCustomerId));
            row.StripeCustomerId = null;
        }

        await db.SaveChangesAsync();

        return (unlinked, skipped);
    }

    public async Task<StripeSupporter> GetStripeSupporterByRecipient(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        return await db.StripeSupporters
            .Where(f => f.GiftReceiverDiscordUserId == discordUserId &&
                        f.Type == StripeSupporterType.GiftedSupporter &&
                        f.DateStarted <= DateTime.UtcNow &&
                        (f.DateEnding == null || f.DateEnding > DateTime.UtcNow))
            .OrderByDescending(o => o.DateStarted)
            .FirstOrDefaultAsync();
    }

    public async Task<PremiumGuildSubscription> GetPremiumGuildSubscription(ulong discordGuildId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var expiryCutoff = DateTime.UtcNow.AddHours(-6);
        return await db.PremiumGuildSubscriptions
            .Where(w => w.DiscordGuildId == discordGuildId &&
                        !w.EntitlementDeleted &&
                        (w.DateEnding == null || w.DateEnding > expiryCutoff))
            .OrderByDescending(o => o.DateStarted)
            .FirstOrDefaultAsync();
    }

    public async Task<List<PremiumGuildSubscription>> GetPremiumGuildSubscriptionsForPurchaser(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var expiryCutoff = DateTime.UtcNow.AddHours(-6);
        return await db.PremiumGuildSubscriptions
            .Where(w => w.PurchaserDiscordUserId == discordUserId &&
                        !w.EntitlementDeleted &&
                        (w.DateEnding == null || w.DateEnding > expiryCutoff))
            .OrderByDescending(o => o.DateStarted)
            .ToListAsync();
    }

    public async Task<PremiumGuildSubscription> GetPremiumGuildSubscriptionById(int subscriptionId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var expiryCutoff = DateTime.UtcNow.AddHours(-6);
        return await db.PremiumGuildSubscriptions
            .Where(w => w.Id == subscriptionId &&
                        !w.EntitlementDeleted &&
                        (w.DateEnding == null || w.DateEnding > expiryCutoff))
            .FirstOrDefaultAsync();
    }

    public async Task<string> GetPremiumGuildMoveError(PremiumGuildSubscription subscription,
        ulong newDiscordGuildId)
    {
        if (subscription == null)
        {
            return "Old server has no active Premium server subscription.";
        }

        if (string.IsNullOrWhiteSpace(subscription.StripeSubscriptionId))
        {
            return subscription.DiscordEntitlementId.HasValue
                ? "Old server's subscription was purchased through Discord. Discord subscriptions are tied to the server and can't be moved."
                : "Old server has no active Premium server subscription.";
        }

        if (subscription.DiscordGuildId == newDiscordGuildId)
        {
            return "Old and new server are the same.";
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        if (!await db.Guilds.AnyAsync(a => a.DiscordGuildId == newDiscordGuildId))
        {
            return "New server could not be found. Is .fmbot in that server?";
        }

        if (PublicProperties.PremiumServers.ContainsKey(newDiscordGuildId) ||
            await GetPremiumGuildSubscription(newDiscordGuildId) != null)
        {
            return "New server already has Premium.";
        }

        return null;
    }

    public async Task<bool> MovePremiumGuildSubscription(PremiumGuildSubscription subscription,
        ulong newDiscordGuildId)
    {
        var oldDiscordGuildId = subscription.DiscordGuildId;

        Log.Information(
            "Moving premium guild subscription {subscriptionId} from {oldDiscordGuildId} to {newDiscordGuildId}",
            subscription.Id, oldDiscordGuildId, newDiscordGuildId);

        await using var db = await this._contextFactory.CreateDbContextAsync();

        var guildNames = await db.Guilds
            .AsNoTracking()
            .Where(w => w.DiscordGuildId == oldDiscordGuildId || w.DiscordGuildId == newDiscordGuildId)
            .Select(s => new { s.DiscordGuildId, s.Name })
            .ToListAsync();
        var oldGuildName = guildNames.FirstOrDefault(f => f.DiscordGuildId == oldDiscordGuildId)?.Name;
        var newGuildName = guildNames.FirstOrDefault(f => f.DiscordGuildId == newDiscordGuildId)?.Name;

        await this._supporterLinkService.MovePremiumGuildSubscriptionAsync(new MovePremiumGuildSubscriptionRequest
        {
            StripeSubscriptionId = subscription.StripeSubscriptionId,
            OldDiscordGuildId = (long)oldDiscordGuildId,
            NewDiscordGuildId = (long)newDiscordGuildId,
            NewGuildName = newGuildName ?? ""
        });

        var updatedRows = await db.PremiumGuildSubscriptions
            .Where(w => w.Id == subscription.Id && w.DiscordGuildId == oldDiscordGuildId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.DiscordGuildId, newDiscordGuildId)
                .SetProperty(p => p.TimesTransferred, p => (p.TimesTransferred ?? 0) + 1)
                .SetProperty(p => p.LastTimeTransferred, DateTime.UtcNow));

        if (updatedRows == 0)
        {
            Log.Warning(
                "Premium guild subscription {subscriptionId} was already moved away from {oldDiscordGuildId}, skipping",
                subscription.Id, oldDiscordGuildId);
            return true;
        }

        bool entitlementsUpdated;
        try
        {
            var oldEntitlementRemoved = await this._discordSkuService.RemoveStripeGuildEntitlement(oldDiscordGuildId);
            var newEntitlementAdded = await this._discordSkuService.AddStripeGuildEntitlement(newDiscordGuildId);
            entitlementsUpdated = oldEntitlementRemoved && newEntitlementAdded;
        }
        catch (Exception e)
        {
            Log.Error(e, "Error moving Discord entitlement for premium guild subscription {subscriptionId}",
                subscription.Id);
            entitlementsUpdated = false;
        }

        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);
        var description = new StringBuilder();
        description.AppendLine("Moved Premium server:");
        description.AppendLine(
            $"- Old: {StringExtensions.Sanitize(oldGuildName ?? "Unknown server")} - `{oldDiscordGuildId}`");
        description.AppendLine(
            $"- New: {StringExtensions.Sanitize(newGuildName ?? "Unknown server")} - `{newDiscordGuildId}`");
        if (subscription.PurchaserDiscordUserId.HasValue)
        {
            description.AppendLine($"- Purchaser: <@{subscription.PurchaserDiscordUserId.Value}>");
        }

        var embed = new EmbedProperties().WithDescription(description.ToString());
        await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

        return entitlementsUpdated;
    }

    public async Task<string> GetExistingStripeCustomerId(ulong discordUserId)
    {
        var stripeSupporter = await GetStripeSupporter(discordUserId);
        if (stripeSupporter?.PurchaserDiscordUserId == discordUserId &&
            !string.IsNullOrWhiteSpace(stripeSupporter.StripeCustomerId))
        {
            return stripeSupporter.StripeCustomerId;
        }

        var guildSubscriptions = await GetPremiumGuildSubscriptionsForPurchaser(discordUserId);
        return guildSubscriptions.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.StripeCustomerId))
            ?.StripeCustomerId;
    }

    public async Task<StripePricing> GetPricing(string userLocale, string existingUserCurrency,
        StripeSupporterType type = StripeSupporterType.Supporter)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var prices = await db.StripePricing
            .Where(w => w.Type == type)
            .ToListAsync();

        if (prices.Count == 0)
        {
            return null;
        }

        StripePricing pricing = null;
        if (existingUserCurrency != null)
        {
            pricing = prices.FirstOrDefault(f =>
                f.Currency.Equals(existingUserCurrency, StringComparison.OrdinalIgnoreCase));
        }

        pricing ??= prices.FirstOrDefault(f => userLocale != null && f.Locales.Any(a => a == userLocale)) ??
                    prices.FirstOrDefault(p => p.Default) ??
                    prices.First();

        if (type == StripeSupporterType.Supporter &&
            string.IsNullOrEmpty(pricing.LifetimePriceId) &&
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() < InteractionConstants.SupporterLinks.LifetimePromoEndsAt)
        {
            var lifetimePriceString = pricing.Currency?.ToLowerInvariant() switch
            {
                "usd" => "$69.99",
                "eur" => "€59.99",
                "brl" => "R$ 379,99",
                "inr" => "₹5,999.99",
                _ => null
            };

            if (lifetimePriceString != null)
            {
                pricing.LifetimePriceId = InteractionConstants.SupporterLinks.LifetimePromoPriceId;
                pricing.LifetimePriceString = lifetimePriceString;
            }
        }

        return pricing;
    }

    public async Task<OpenCollectiveUser> GetOpenCollectiveSupporter(string openCollectiveId)
    {
        var openCollectiveSupporters = await this._openCollectiveService.GetOpenCollectiveOverview();

        return openCollectiveSupporters.Users.FirstOrDefault(f => f.Id == openCollectiveId);
    }

    public async Task<OpenCollectiveOverview> GetOpenCollectiveSupporters()
    {
        return await this._openCollectiveService.GetOpenCollectiveOverview();
    }

    public async Task<Supporter> OpenCollectiveSupporterExpired(Supporter supporter)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        Log.Information("Removing supporter status for {supporterName} - {openCollectiveId}", supporter.Name,
            supporter.OpenCollectiveId);
        if (supporter.DiscordUserId.HasValue)
        {
            var otherActiveSupporter = await db.Supporters
                .FirstOrDefaultAsync(w =>
                    w.DiscordUserId == supporter.DiscordUserId.Value &&
                    w.SupporterId != supporter.SupporterId &&
                    w.Expired != true);

            var activeStripeSupporter = await db.StripeSupporters
                .FirstOrDefaultAsync(w =>
                    (w.PurchaserDiscordUserId == supporter.DiscordUserId.Value && w.Type == StripeSupporterType.Supporter ||
                     w.GiftReceiverDiscordUserId == supporter.DiscordUserId.Value) &&
                    !w.EntitlementDeleted &&
                    (!w.DateEnding.HasValue || w.DateEnding > DateTime.UtcNow));

            if (otherActiveSupporter != null || activeStripeSupporter != null)
            {
                Log.Information(
                    "Expiring OpenCollective supporter without removing supporter status - has other active subscription - {discordUserId}",
                    supporter.DiscordUserId);
            }
            else
            {
                var user = await db.Users
                    .AsQueryable()
                    .FirstOrDefaultAsync(f => f.DiscordUserId == supporter.DiscordUserId);

                if (user != null)
                {
                    user.UserType = UserType.User;

                    if (user.DataSource != DataSource.LastFm)
                    {
                        user.DataSource = DataSource.LastFm;
                        _ = this._indexService.RecalculateTopLists(user);
                    }

                    db.Update(user);

                    Log.Information("Removed supporter status from Discord account {discordUserId} - {lastFmUsername}",
                        user.DiscordUserId, user.UserNameLastFM);
                }
            }
        }

        supporter.Expired = true;
        supporter.SupporterMessagesEnabled = false;
        supporter.VisibleInOverview = false;

        db.Update(supporter);

        await db.SaveChangesAsync();

        if (this._botSettings.Bot.SupporterAuditLogWebhookUrl != null)
        {
            var supporterAuditLogChannel = WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

            var embed = new EmbedProperties();

            embed.WithTitle("Supporter expiry processed");
            embed.WithDescription($"Name: `{supporter.Name}`\n" +
                                  $"OpenCollective ID: `{supporter.OpenCollectiveId}`\n" +
                                  $"Subscription type: `{supporter.SubscriptionType}`");

            await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
        }

        return supporter;
    }

    public async Task CheckForNewOcSupporters()
    {
        var openCollectiveSupporters = await this._openCollectiveService.GetOpenCollectiveOverview();

        if (openCollectiveSupporters == null)
        {
            Log.Error("Error while checking newsupporters - response null");
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var existingSupporters = await db.Supporters
            .Where(w => w.OpenCollectiveId != null)
            .ToListAsync();

        var supporterUpdateChannel = WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterUpdatesWebhookUrl);
        var supporterAuditLogChannel = WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var newSupporter in openCollectiveSupporters.Users.Where(w =>
                     w.LastPayment >= DateTime.UtcNow.AddHours(-6)))
        {
            var cacheKey = $"new-supporter-{newSupporter.Id}";
            if (this._cache.TryGetValue(cacheKey, out _))
            {
                continue;
            }

            var embed = new EmbedProperties();

            var existingSupporter = existingSupporters.FirstOrDefault(f => f.OpenCollectiveId == newSupporter.Id);
            if (existingSupporter is { Expired: true })
            {
                embed.WithTitle("Monthly supporter has re-activated their subscription");
                embed.WithDescription($"Name: `{newSupporter.Name}`\n" +
                                      $"OpenCollective ID: `{newSupporter.Id}`\n" +
                                      $"Subscription type: `{newSupporter.SubscriptionType}`\n\n" +
                                      $"No action should be required. Check <#821661156652875856> if it's reactivated in there.");

                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
                await supporterUpdateChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                this._cache.Set(cacheKey, 1, TimeSpan.FromDays(1));

                return;
            }

            if (existingSupporter != null)
            {
                return;
            }

            if (newSupporter.Transactions.Count > 3)
            {
                return;
            }

            embed.WithTitle("New supporter on OpenCollective!");
            embed.WithDescription($"Name: `{newSupporter.Name}`\n" +
                                  $"OpenCollective ID: `{newSupporter.Id}`\n" +
                                  $"Subscription type: `{newSupporter.SubscriptionType}`\n\n");

            await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties
                { Content = $"`.addsupporter \"discordUserId\" \"{newSupporter.Id}\"`", Embeds = [embed] });
            await supporterUpdateChannel.ExecuteAsync(new WebhookMessageProperties
                { Content = $"`.addsupporter \"discordUserId\" \"{newSupporter.Id}\"`", Embeds = [embed] });

            this._cache.Set(cacheKey, 1, TimeSpan.FromDays(1));
        }
    }

    public async Task UpdateExistingOpenCollectiveSupporters()
    {
        var openCollectiveSupporters = await this._openCollectiveService.GetOpenCollectiveOverview();

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var existingSupporters = await db.Supporters
            .Where(w => w.OpenCollectiveId != null)
            .ToListAsync();

        var supporterUpdateChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterUpdatesWebhookUrl);
        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var existingSupporter in existingSupporters)
        {
            var openCollectiveSupporter =
                openCollectiveSupporters.Users.FirstOrDefault(f => f.Id == existingSupporter.OpenCollectiveId);

            if (openCollectiveSupporter != null)
            {
                var currentSubscriptionType = existingSupporter.SubscriptionType.GetValueOrDefault();
                var newSubscriptionType = openCollectiveSupporter.SubscriptionType;

                if (existingSupporter.LastPayment != openCollectiveSupporter.LastPayment ||
                    existingSupporter.Name != openCollectiveSupporter.Name)
                {
                    Log.Information(
                        "Updating last payment date for supporter {supporterName} from {currentDate} to {newDate}",
                        existingSupporter.Name, existingSupporter.LastPayment, openCollectiveSupporter.LastPayment);

                    existingSupporter.LastPayment = openCollectiveSupporter.LastPayment;
                    existingSupporter.Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);

                    Log.Information("Updating name for supporter {supporterName} to {newName}", existingSupporter.Name,
                        openCollectiveSupporter.Name);
                    existingSupporter.Name = openCollectiveSupporter.Name;

                    if (existingSupporter.Expired == true &&
                        openCollectiveSupporter.LastPayment >= DateTime.UtcNow.AddHours(-3))
                    {
                        Log.Information("Re-activating supporter status for {supporterName} - {openCollectiveId}",
                            existingSupporter.Name, existingSupporter.OpenCollectiveId);
                        var reActivateDescription = new StringBuilder();

                        if (existingSupporter.DiscordUserId.HasValue)
                        {
                            await ModifyGuildRole(existingSupporter.DiscordUserId.Value);
                            await RunFullUpdate(existingSupporter.DiscordUserId.Value);
                            await ReActivateSupporterUser(existingSupporter);
                            reActivateDescription.AppendLine($"DiscordUserId: `{existingSupporter.DiscordUserId}`");
                        }
                        else
                        {
                            reActivateDescription.AppendLine($"DiscordUserId: ⚠️ No Discord user attached");
                        }

                        existingSupporter.Expired = false;
                        existingSupporter.SupporterMessagesEnabled = true;
                        existingSupporter.VisibleInOverview = true;

                        reActivateDescription.AppendLine($"Name: `{existingSupporter.Name}`");
                        reActivateDescription.AppendLine($"LastPayment: `{existingSupporter.LastPayment}`");
                        if (currentSubscriptionType != newSubscriptionType)
                        {
                            reActivateDescription.AppendLine(
                                $"Subscription type: `{Enum.GetName(newSubscriptionType)}` **(updated from `{Enum.GetName(currentSubscriptionType)}`)**");
                        }
                        else
                        {
                            reActivateDescription.AppendLine(
                                $"Subscription type: `{Enum.GetName(newSubscriptionType)}`");
                        }

                        reActivateDescription.AppendLine($"Notes: `{existingSupporter.Notes}`");

                        var reactivateEmbed = new EmbedProperties();
                        reactivateEmbed.WithTitle("Re-activated supporter");
                        reactivateEmbed.WithDescription(reActivateDescription.ToString());

                        await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [reactivateEmbed] });
                    }

                    var updatedDescription = new StringBuilder();
                    updatedDescription.AppendLine($"Name: `{existingSupporter.Name}`");
                    updatedDescription.AppendLine($"LastPayment: `{existingSupporter.LastPayment}`");
                    if (currentSubscriptionType != newSubscriptionType)
                    {
                        updatedDescription.AppendLine(
                            $"Subscription type: `{Enum.GetName(newSubscriptionType)}` **(updated from `{Enum.GetName(currentSubscriptionType)}`)**");
                        existingSupporter.SubscriptionType = newSubscriptionType;
                    }
                    else
                    {
                        updatedDescription.AppendLine($"Subscription type: `{Enum.GetName(newSubscriptionType)}`");
                    }

                    updatedDescription.AppendLine($"Notes: `{existingSupporter.Notes}`");

                    db.Update(existingSupporter);
                    await db.SaveChangesAsync();

                    var embed = new EmbedProperties();
                    embed.WithTitle("Updated supporter");
                    embed.WithDescription(updatedDescription.ToString());

                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
                }
            }

            if (existingSupporter.SubscriptionType == SubscriptionType.MonthlyOpenCollective)
            {
                if (existingSupporter.Expired != true && existingSupporter.LastPayment > DateTime.UtcNow.AddDays(-63) &&
                    existingSupporter.LastPayment < DateTime.UtcNow.AddDays(-60))
                {
                    Log.Information("Monthly supporter expiration detected for {supporterName} - {discordUserId}",
                        existingSupporter.Name, existingSupporter.DiscordUserId);

                    var cacheKey = $"supporter-monthly-expired-{existingSupporter.OpenCollectiveId}";
                    if (this._cache.TryGetValue(cacheKey, out _))
                    {
                        continue;
                    }

                    var embed = new EmbedProperties();

                    embed.WithTitle("Monthly supporter expired");
                    embed.WithDescription(OpenCollectiveSupporterToEmbedDescription(existingSupporter));

                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties
                    {
                        Content =
                            $"`.removesupporter {existingSupporter.DiscordUserId}`",
                        Embeds = [embed]
                    });
                    await supporterUpdateChannel.ExecuteAsync(new WebhookMessageProperties
                    {
                        Content =
                            $"`.removesupporter {existingSupporter.DiscordUserId}`",
                        Embeds = [embed]
                    });

                    this._cache.Set(cacheKey, 1, TimeSpan.FromDays(2));
                }
            }

            if (existingSupporter.SubscriptionType == SubscriptionType.YearlyOpenCollective)
            {
                if (existingSupporter.Expired != true &&
                    existingSupporter.LastPayment > DateTime.UtcNow.AddDays(-388) &&
                    existingSupporter.LastPayment < DateTime.UtcNow.AddDays(-385))
                {
                    Log.Information("Yearly supporter expiration detected for {supporterName} - {discordUserId}",
                        existingSupporter.Name, existingSupporter.DiscordUserId);

                    var cacheKey = $"supporter-yearly-expired-{existingSupporter.OpenCollectiveId}";
                    if (this._cache.TryGetValue(cacheKey, out _))
                    {
                        continue;
                    }

                    var embed = new EmbedProperties();

                    embed.WithTitle("Yearly supporter expired");
                    embed.WithDescription(OpenCollectiveSupporterToEmbedDescription(existingSupporter));

                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties
                    {
                        Content =
                            $"`.removesupporter {existingSupporter.DiscordUserId}`",
                        Embeds = [embed]
                    });
                    await supporterUpdateChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                    this._cache.Set(cacheKey, 1, TimeSpan.FromDays(2));
                }
            }
        }
    }

    private static string OpenCollectiveSupporterToEmbedDescription(Supporter supporter)
    {
        return $"Name: `{supporter.Name}`\n" +
               $"OC ID: `{supporter.OpenCollectiveId}`\n" +
               $"Discord ID: `{supporter.DiscordUserId}`\n" +
               $"Type: `{supporter.SubscriptionType}`\n" +
               $"Notes: `{supporter.Notes}`";
    }

    public async Task UpdateSingleDiscordSupporter(ulong discordUserId)
    {
        var discordSupporters = await this._discordSkuService.GetGroupedEntitlements(discordUserId);

        await UpdateDiscordSupporters(discordSupporters);
    }

    public async Task AddLatestDiscordSupporters()
    {
        var discordSupporters =
            await this._discordSkuService.GetGroupedEntitlements(
                after: DateTime.UtcNow.AddDays(-1).ToSnowflake());

        await UpdateDiscordSupporters(discordSupporters);
    }

    public async Task SendPremiumGuildWelcomeMessages()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var pendingWelcomes = await db.PremiumGuildSubscriptions
            .Where(w => !w.WelcomeMessageSent &&
                        !w.EntitlementDeleted &&
                        (w.DateEnding == null || w.DateEnding > DateTime.UtcNow))
            .ToListAsync();

        if (pendingWelcomes.Count == 0)
        {
            return;
        }

        foreach (var subscription in pendingWelcomes)
        {
            if (!PublicProperties.PremiumServers.ContainsKey(subscription.DiscordGuildId))
            {
                continue;
            }

            await SendClaimedPremiumGuildWelcome(db, subscription, "timer-job");
        }
    }

    public async Task TrySendPremiumGuildWelcomeMessage(ulong discordGuildId)
    {
        var currentUser = this._client.GetCurrentUser();
        if (currentUser == null || currentUser.Id == Constants.BotBetaId)
        {
            return;
        }

        if (!PublicProperties.PremiumServers.ContainsKey(discordGuildId))
        {
            Log.Debug(
                "PremiumGuildWelcome: guild {discordGuildId} not premium-cached yet, deferring welcome DM to timer job",
                discordGuildId);
            return;
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var subscription = await db.PremiumGuildSubscriptions
            .Where(w => w.DiscordGuildId == discordGuildId &&
                        !w.WelcomeMessageSent &&
                        !w.EntitlementDeleted &&
                        (w.DateEnding == null || w.DateEnding > DateTime.UtcNow))
            .OrderByDescending(w => w.DateStarted)
            .FirstOrDefaultAsync();

        if (subscription == null)
        {
            Log.Debug("PremiumGuildWelcome: no pending welcome for guild {discordGuildId}", discordGuildId);
            return;
        }

        await SendClaimedPremiumGuildWelcome(db, subscription, "entitlement-event");
    }

    private async Task SendClaimedPremiumGuildWelcome(FMBotDbContext db, PremiumGuildSubscription subscription,
        string source)
    {
        var claimed = await db.PremiumGuildSubscriptions
            .Where(w => w.Id == subscription.Id && !w.WelcomeMessageSent)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.WelcomeMessageSent, true));

        if (claimed == 0)
        {
            Log.Information(
                "PremiumGuildWelcome: guild {discordGuildId} subscription {subscriptionId} already claimed elsewhere, not sending again (source {source})",
                subscription.DiscordGuildId, subscription.Id, source);
            return;
        }

        if (!subscription.PurchaserDiscordUserId.HasValue)
        {
            Log.Warning(
                "PremiumGuildWelcome: guild {discordGuildId} subscription {subscriptionId} has no purchaser, cannot send welcome DM (source {source})",
                subscription.DiscordGuildId, subscription.Id, source);
            return;
        }

        await ModifyPremiumGuildRole(subscription.PurchaserDiscordUserId.Value);

        try
        {
            var guild = await db.Guilds
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.DiscordGuildId == subscription.DiscordGuildId);
            var user = await this._client.Rest.GetUserAsync(subscription.PurchaserDiscordUserId.Value);

            if (user == null)
            {
                Log.Warning(
                    "PremiumGuildWelcome: purchaser {discordUserId} for guild {discordGuildId} could not be resolved, welcome DM not sent (subscription {subscriptionId}, source {source})",
                    subscription.PurchaserDiscordUserId, subscription.DiscordGuildId, subscription.Id, source);
                return;
            }

            await SendPremiumGuildWelcomeMessage(user, guild?.Name, subscription.DiscordGuildId);

            Log.Information(
                "PremiumGuildWelcome: sent welcome DM to {discordUserId} for guild {discordGuildId} (subscription {subscriptionId}, source {source})",
                subscription.PurchaserDiscordUserId, subscription.DiscordGuildId, subscription.Id, source);
        }
        catch (Exception e)
        {
            Log.Error(e,
                "PremiumGuildWelcome: failed to send welcome DM to {discordUserId} for guild {discordGuildId} (subscription {subscriptionId}, source {source})",
                subscription.PurchaserDiscordUserId, subscription.DiscordGuildId, subscription.Id, source);
        }
    }

    public async Task SendPremiumGuildWelcomeMessage(NetCord.User discordUser, string guildName,
        ulong discordGuildId)
    {
        var container = new ComponentContainerProperties
        {
            AccentColor = DiscordConstants.InformationColorBlue
        };

        var serverLink = $"https://discord.com/channels/{discordGuildId}";
        var intro = new StringBuilder();
        intro.AppendLine("## ✨ Thank you for getting .fmbot Premium server!");
        intro.Append(guildName != null
            ? $"Premium is now active for **[{StringExtensions.Sanitize(guildName)}]({serverLink})**. Here's how to get the most out of it."
            : $"Premium is now active for [your server]({serverLink}). Here's how to get the most out of it.");

        container.AddComponent(new TextDisplayProperties(intro.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var automation = new StringBuilder();
        automation.AppendLine("### 👑 Generate crowns automatically");
        automation.AppendLine("- `/settings` — Open the crowns section, then the crownseeder, and pick a daily, weekly or monthly schedule");
        automation.AppendLine("- Running the crownseeder manually stays available too");
        container.AddComponent(new TextDisplayProperties(automation.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var autoposts = new StringBuilder();
        autoposts.AppendLine("### 📊 Set up autoposts");
        autoposts.AppendLine("- `.autoposts` — Pick a channel and a weekly or monthly schedule");
        autoposts.AppendLine("- Server recaps and your server's top artists, albums and tracks get posted automatically");
        container.AddComponent(new TextDisplayProperties(autoposts.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var branding = new StringBuilder();
        branding.AppendLine("### 🤖 Give the bot your server's look");
        branding.AppendLine("- `.botbranding` — Set a custom avatar by attaching an image, or let the featured rotation be based on your own members");
        branding.AppendLine("- Sponsored messages under charts are now hidden automatically");
        container.AddComponent(new TextDisplayProperties(branding.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var memberPerks = new StringBuilder();
        memberPerks.AppendLine("### 🎮 Perks for every member");
        memberPerks.AppendLine("- Everyone can now play 60 daily Jumble and Pixel Jumble games");
        memberPerks.AppendLine("- Everyone can use `.lyrics`");
        memberPerks.AppendLine($"- `.servershortcuts` — Create text command shortcuts that work for the whole server");
        container.AddComponent(new TextDisplayProperties(memberPerks.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        var filtering = new StringBuilder();
        filtering.AppendLine("### ⚙️ Fine-tune WhoKnows");
        filtering.AppendLine("- `.allowedroles` & `.blockedroles` — Control which roles show in server-wide charts");
        filtering.AppendLine("- `.serveractivitythreshold` — Filter out inactive members");
        filtering.AppendLine("- `.botmanagementroles` — Let trusted roles manage and configure .fmbot");
        container.AddComponent(new TextDisplayProperties(filtering.ToString()));
        container.AddComponent(new ComponentSeparatorProperties());

        container.AddComponent(new ComponentSectionProperties(
            new ButtonProperties(InteractionConstants.PremiumServer.MyServers, "My Premium servers",
                ButtonStyle.Secondary))
        {
            Components =
            [
                new TextDisplayProperties(
                    $"**[Click here to go back to the server]({serverLink})** \n" +
                    $"-# View all your Premium servers with the button on the right.")
            ]
        });

        var dmChannel = await this._userService.GetDmChannel(discordUser);
        await dmChannel.SendMessageAsync(new MessageProperties
        {
            Components = [container],
            Flags = MessageFlags.IsComponentsV2,
            AllowedMentions = AllowedMentionsProperties.None
        });
    }

    public async Task SyncDiscordPremiumGuilds()
    {
        var guildEntitlements = await this._discordSkuService.GetGuildEntitlements();

        await UpdateDiscordPremiumGuilds(guildEntitlements);
    }

    public async Task UpdateSingleDiscordPremiumGuild(ulong discordGuildId)
    {
        var guildEntitlements = await this._discordSkuService.GetGuildEntitlements(discordGuildId);

        await UpdateDiscordPremiumGuilds(guildEntitlements);
    }

    public async Task UpdateDiscordPremiumGuilds(List<DiscordGuildEntitlement> guildEntitlements)
    {
        if (guildEntitlements == null || guildEntitlements.Count == 0)
        {
            return;
        }

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var existingSubscriptions = await db.PremiumGuildSubscriptions
            .Where(w => w.DiscordEntitlementId != null)
            .ToListAsync();

        var entitlementGuildIds = guildEntitlements.Select(s => s.DiscordGuildId).ToList();
        var expiryCutoff = DateTime.UtcNow.AddHours(-6);
        var activeNonDiscordGuildIds = await db.PremiumGuildSubscriptions
            .Where(w => w.DiscordEntitlementId == null &&
                        !w.EntitlementDeleted &&
                        (w.DateEnding == null || w.DateEnding > expiryCutoff) &&
                        entitlementGuildIds.Contains(w.DiscordGuildId))
            .Select(s => s.DiscordGuildId)
            .ToListAsync();

        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var entitlement in guildEntitlements)
        {
            var existingSubscription =
                existingSubscriptions.FirstOrDefault(f => f.DiscordGuildId == entitlement.DiscordGuildId);

            if (existingSubscription == null && entitlement.Active)
            {
                if (activeNonDiscordGuildIds.Contains(entitlement.DiscordGuildId))
                {
                    Log.Warning(
                        "Skipped Discord premium guild subscription for {discordGuildId}: guild already has an active non-Discord subscription",
                        entitlement.DiscordGuildId);

                    var duplicateEmbed = new EmbedProperties().WithDescription(
                        $"⚠️ Discord premium entitlement for {entitlement.DiscordGuildId} not added — guild already has an active subscription on another rail. Refund one to resolve the duplicate.");
                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [duplicateEmbed] });

                    continue;
                }

                Log.Information("Adding Discord premium guild subscription for {discordGuildId}",
                    entitlement.DiscordGuildId);

                await db.PremiumGuildSubscriptions.AddAsync(new PremiumGuildSubscription
                {
                    DiscordGuildId = entitlement.DiscordGuildId,
                    PurchaserDiscordUserId = entitlement.PurchaserDiscordUserId,
                    DiscordEntitlementId = entitlement.EntitlementId,
                    DateStarted = entitlement.StartsAt ?? DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
                    DateEnding = entitlement.EndsAt,
                    EntitlementDeleted = false,
                    PurchaseSource = "discord-sku"
                });

                var purchaser = entitlement.PurchaserDiscordUserId.HasValue
                    ? $"<@{entitlement.PurchaserDiscordUserId}>"
                    : "unknown";
                var endDate = entitlement.EndsAt.HasValue
                    ? $"Ends <t:{((DateTimeOffset)entitlement.EndsAt.Value).ToUnixTimeSeconds()}:f>"
                    : "No end date";

                var embed = new EmbedProperties().WithDescription(
                    $"Added Discord premium server {entitlement.DiscordGuildId}\n" +
                    $"-# *Purchaser {purchaser} — {endDate}*");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                continue;
            }

            if (existingSubscription != null &&
                (existingSubscription.DateEnding != entitlement.EndsAt ||
                 existingSubscription.EntitlementDeleted == entitlement.Active))
            {
                Log.Information("Updating Discord premium guild subscription for {discordGuildId}",
                    entitlement.DiscordGuildId);

                existingSubscription.DiscordEntitlementId = entitlement.EntitlementId;
                existingSubscription.DateEnding = entitlement.EndsAt;
                existingSubscription.EntitlementDeleted = !entitlement.Active;

                db.Update(existingSubscription);

                var endDate = entitlement.EndsAt.HasValue
                    ? $"end date <t:{((DateTimeOffset)entitlement.EndsAt.Value).ToUnixTimeSeconds()}:f>"
                    : "no end date";

                var embed = new EmbedProperties().WithDescription(
                    $"Updated Discord premium server {entitlement.DiscordGuildId}\n" +
                    $"-# *Active {entitlement.Active} — {endDate}*");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
            }
        }

        await db.SaveChangesAsync();
    }

    public async Task UpdateDiscordSupporters(List<DiscordEntitlement> groupedEntitlements)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var existingSupporters = await db.Supporters
            .Where(w =>
                w.DiscordUserId != null &&
                w.SubscriptionType == SubscriptionType.Discord || w.SubscriptionType == SubscriptionType.Stripe)
            .ToListAsync();

        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var userEntitlements in groupedEntitlements)
        {
            var type = userEntitlements.StartsAt == null ? SubscriptionType.Stripe : SubscriptionType.Discord;
            var existingSupporter =
                existingSupporters.FirstOrDefault(f => f.DiscordUserId == userEntitlements.DiscordUserId &&
                                                       f.SubscriptionType == type);

            if (existingSupporter == null && userEntitlements.Active)
            {
                Log.Information("Adding Discord supporter {discordUserId}", userEntitlements.DiscordUserId);

                var newSupporter = await AddDiscordSupporter(userEntitlements.DiscordUserId, userEntitlements);
                await ModifyGuildRole(userEntitlements.DiscordUserId);
                await RunFullUpdate(userEntitlements.DiscordUserId);

                var user = await this._client.Rest.GetUserAsync(userEntitlements.DiscordUserId);
                var stripeSub = await this.GetStripeSupporterByRecipient(userEntitlements.DiscordUserId);
                var isGifted = stripeSub?.Type == StripeSupporterType.GiftedSupporter;

                if (user != null)
                {
                    try
                    {
                        await SendSupporterWelcomeMessage(user, newSupporter, false, isGifted, stripeSub);
                    }
                    catch (Exception e)
                    {
                        Log.Error(e, "Could not send welcome dm to new Discord supporter {discordUserId}",
                            userEntitlements.DiscordUserId);
                    }
                }

                if (isGifted && stripeSub != null)
                {
                    try
                    {
                        var purchaser = await this._client.Rest.GetUserAsync(stripeSub.PurchaserDiscordUserId);
                        if (purchaser != null)
                        {
                            await SendGiftPurchaserThankYouMessage(purchaser, stripeSub);
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Error(e, "Could not send gift purchaser thank you message to {purchaserDiscordUserId}",
                            stripeSub.PurchaserDiscordUserId);
                    }
                }

                var subType = Enum.GetName(newSupporter.SubscriptionType.Value);
                var auditLogMessage = new StringBuilder();
                auditLogMessage.Append(isGifted
                    ? $"Added **gifted** {subType} supporter {userEntitlements.DiscordUserId} — <@{userEntitlements.DiscordUserId}>"
                    : $"Added {subType} supporter {userEntitlements.DiscordUserId} — <@{userEntitlements.DiscordUserId}>");

                if (newSupporter.SubscriptionType.Value == SubscriptionType.Stripe)
                {
                    stripeSub ??= await this.GetStripeSupporter(userEntitlements.DiscordUserId);

                    auditLogMessage.AppendLine();
                    auditLogMessage.Append(
                        $"-# *Source {stripeSub.PurchaseSource} — Ends <t:{((DateTimeOffset?)stripeSub.DateEnding)?.ToUnixTimeSeconds()}:f>*");

                    if (isGifted)
                    {
                        auditLogMessage.AppendLine();
                        auditLogMessage.Append(
                            $"-# *Gift from {stripeSub.PurchaserDiscordUserId} — <@{stripeSub.PurchaserDiscordUserId}>*");
                    }
                }

                var embed = new EmbedProperties().WithDescription(auditLogMessage.ToString());
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                Log.Information("Added supporter {discordUserId} - {subscriptionType}", userEntitlements.DiscordUserId,
                    newSupporter.SubscriptionType);

                continue;
            }

            if (existingSupporter != null)
            {
                if (existingSupporter.LastPayment != userEntitlements.EndsAt && existingSupporter.Expired != true)
                {
                    Log.Information("Updating Discord supporter {discordUserId}", userEntitlements.DiscordUserId);
                    var oldDate = existingSupporter.LastPayment;

                    existingSupporter.LastPayment = userEntitlements.EndsAt;
                    existingSupporter.Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);

                    db.Update(existingSupporter);
                    await db.SaveChangesAsync();

                    var endDate = userEntitlements.EndsAt.HasValue
                        ? $"<t:{((DateTimeOffset?)userEntitlements.EndsAt)?.ToUnixTimeSeconds()}:f>"
                        : "no end date";

                    var subType = Enum.GetName(existingSupporter.SubscriptionType.Value);
                    var embed = new EmbedProperties().WithDescription(
                        $"Updated {subType} supporter {userEntitlements.DiscordUserId} - <@{userEntitlements.DiscordUserId}>\n" +
                        $"*End date from <t:{((DateTimeOffset?)oldDate)?.ToUnixTimeSeconds()}:f> to {endDate}*");
                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
                }

                if (existingSupporter.Expired == true && userEntitlements.Active)
                {
                    Log.Information("Re-activating Discord supporter {discordUserId}", userEntitlements.DiscordUserId);

                    var reActivatedSupporter = await ReActivateSupporter(existingSupporter, userEntitlements);
                    await ModifyGuildRole(userEntitlements.DiscordUserId);
                    await RunFullUpdate(userEntitlements.DiscordUserId);

                    var user = await this._client.Rest.GetUserAsync(userEntitlements.DiscordUserId);
                    var stripeSub = await this.GetStripeSupporterByRecipient(userEntitlements.DiscordUserId);
                    var isGifted = stripeSub?.Type == StripeSupporterType.GiftedSupporter;

                    if (user != null)
                    {
                        try
                        {
                            await SendSupporterWelcomeMessage(user, reActivatedSupporter, true, isGifted,
                                stripeSub);
                        }
                        catch (Exception e)
                        {
                            Log.Error(e, "Could not send welcome dm to new Discord supporter {discordUserId}",
                                userEntitlements.DiscordUserId);
                        }
                    }

                    if (isGifted && stripeSub != null)
                    {
                        try
                        {
                            var purchaser = await this._client.Rest.GetUserAsync(stripeSub.PurchaserDiscordUserId);
                            if (purchaser != null)
                            {
                                await SendGiftPurchaserThankYouMessage(purchaser, stripeSub);
                            }
                        }
                        catch (Exception e)
                        {
                            Log.Error(e, "Could not send gift purchaser thank you message to {purchaserDiscordUserId}",
                                stripeSub.PurchaserDiscordUserId);
                        }
                    }

                    var subType = Enum.GetName(existingSupporter.SubscriptionType.Value);

                    var auditLogMessage = new StringBuilder();
                    auditLogMessage.Append(isGifted
                        ? $"Re-activated **gifted** {subType} supporter {userEntitlements.DiscordUserId} — <@{userEntitlements.DiscordUserId}>"
                        : $"Re-activated {subType} supporter {userEntitlements.DiscordUserId} — <@{userEntitlements.DiscordUserId}>");

                    if (reActivatedSupporter.SubscriptionType.Value == SubscriptionType.Stripe)
                    {
                        stripeSub ??= await this.GetStripeSupporter(userEntitlements.DiscordUserId);

                        auditLogMessage.AppendLine();
                        auditLogMessage.Append(
                            $"-# *Source {stripeSub.PurchaseSource} — Ends <t:{((DateTimeOffset?)stripeSub.DateEnding)?.ToUnixTimeSeconds()}:f>*");

                        if (isGifted)
                        {
                            auditLogMessage.AppendLine();
                            auditLogMessage.Append(
                                $"-# *Gift from {stripeSub.PurchaserDiscordUserId} — <@{stripeSub.PurchaserDiscordUserId}>*");
                        }
                    }

                    var embed = new EmbedProperties().WithDescription(auditLogMessage.ToString());
                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                    Log.Information("Re-activated Discord supporter {discordUserId}", userEntitlements.DiscordUserId);

                    continue;
                }

                if (existingSupporter.Expired != true && !userEntitlements.Active)
                {
                    if (await DiscordSubbedElsewhereExpiryFlow(existingSupporter, userEntitlements,
                            supporterAuditLogChannel))
                    {
                        continue;
                    }

                    Log.Information("Removing Discord supporter {discordUserId}", userEntitlements.DiscordUserId);

                    var fmbotUser = await
                        db.Users.FirstOrDefaultAsync(f => f.DiscordUserId == userEntitlements.DiscordUserId);

                    var hadImported = fmbotUser != null && fmbotUser.DataSource != DataSource.LastFm;

                    await ExpireSupporter(userEntitlements.DiscordUserId, existingSupporter);
                    await ModifyGuildRole(userEntitlements.DiscordUserId, false);
                    await RunFullUpdate(userEntitlements.DiscordUserId);

                    var user = await this._client.Rest.GetUserAsync(userEntitlements.DiscordUserId);
                    if (user != null)
                    {
                        await SendSupporterGoodbyeMessage(user, hadImported);
                    }

                    var subType = Enum.GetName(existingSupporter.SubscriptionType.Value);
                    var embed = new EmbedProperties().WithDescription(
                        $"Removed {subType} supporter {userEntitlements.DiscordUserId} - <@{userEntitlements.DiscordUserId}>");
                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                    Log.Information("Removed Discord supporter {discordUserId}", userEntitlements.DiscordUserId);
                }
            }
        }
    }

    public async Task CheckExpiredDiscordSupporters()
    {
        var expiredDate = DateTime.UtcNow.AddDays(-3);
        var modifiedDate = DateTime.UtcNow.AddDays(-20);

        await using var db = await this._contextFactory.CreateDbContextAsync();
        var possiblyExpiredSupporters = await db.Supporters
            .Where(w =>
                w.DiscordUserId != null &&
                (w.SubscriptionType == SubscriptionType.Discord || w.SubscriptionType == SubscriptionType.Stripe) &&
                w.Expired != true &&
                (w.LastPayment.HasValue &&
                 w.LastPayment.Value < expiredDate ||
                 w.Modified.HasValue &&
                 w.Modified < modifiedDate ||
                 w.Modified == null))
            .ToListAsync();

        Log.Information("Checking expired supporters - {count} possibly expired", possiblyExpiredSupporters.Count);

        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var existingSupporter in possiblyExpiredSupporters)
        {
            var userEntitlements =
                await this._discordSkuService.GetGroupedEntitlements(existingSupporter.DiscordUserId.Value);

            var discordSupporter = userEntitlements.FirstOrDefault();

            if (discordSupporter == null)
            {
                Log.Information("Expired Discord supporter is not found in Discord API - {discordUserId}",
                    existingSupporter.DiscordUserId);
                continue;
            }

            if (existingSupporter.LastPayment != discordSupporter.EndsAt)
            {
                Log.Information("Updating Discord supporter {discordUserId}", discordSupporter.DiscordUserId);

                var oldDate = existingSupporter.LastPayment;

                existingSupporter.LastPayment = discordSupporter.EndsAt;
                existingSupporter.Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
                db.Update(existingSupporter);
                await db.SaveChangesAsync();

                var endDate = discordSupporter.EndsAt.HasValue
                    ? $"<t:{((DateTimeOffset?)discordSupporter.EndsAt)?.ToUnixTimeSeconds()}:f>"
                    : "no end date";

                var embed = new EmbedProperties().WithDescription(
                    $"Updated Discord supporter {discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>\n" +
                    $"*End date from <t:{((DateTimeOffset?)oldDate)?.ToUnixTimeSeconds()}:f> to {endDate}*");

                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                continue;
            }

            if (existingSupporter.Expired != true && !discordSupporter.Active)
            {
                if (await DiscordSubbedElsewhereExpiryFlow(existingSupporter, discordSupporter,
                        supporterAuditLogChannel))
                {
                    continue;
                }

                Log.Information("Removing Discord supporter {discordUserId}", discordSupporter.DiscordUserId);

                var fmbotUser = await
                    db.Users.FirstOrDefaultAsync(f => f.DiscordUserId == discordSupporter.DiscordUserId);

                var hadImported = fmbotUser != null && fmbotUser.DataSource != DataSource.LastFm;

                await ExpireSupporter(discordSupporter.DiscordUserId, existingSupporter);
                await ModifyGuildRole(discordSupporter.DiscordUserId, false);
                await RunFullUpdate(discordSupporter.DiscordUserId);

                var user = await this._client.Rest.GetUserAsync(discordSupporter.DiscordUserId);
                if (user != null)
                {
                    await SendSupporterGoodbyeMessage(user, hadImported);
                }

                var embed = new EmbedProperties().WithDescription(
                    $"Removed Discord supporter {discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                Log.Information("Removed Discord supporter {discordUserId}", discordSupporter.DiscordUserId);

                continue;
            }

            if (discordSupporter.Active)
            {
                existingSupporter.Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
                db.Update(existingSupporter);
                await db.SaveChangesAsync();
            }

            await Task.Delay(500);
        }
    }

    private async Task<bool> DiscordSubbedElsewhereExpiryFlow(Supporter existingSupporter,
        DiscordEntitlement discordSupporter,
        WebhookClient supporterAuditLogChannel)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var otherSupporterSubscription = await db.Supporters
            .Where(w =>
                w.DiscordUserId != null &&
                w.SupporterId != existingSupporter.SupporterId &&
                w.Expired != true)
            .FirstOrDefaultAsync(f => f.DiscordUserId == existingSupporter.DiscordUserId.Value);

        if (otherSupporterSubscription != null)
        {
            if (otherSupporterSubscription.SubscriptionType == SubscriptionType.LifetimeOpenCollective ||
                otherSupporterSubscription.SubscriptionType == SubscriptionType.YearlyOpenCollective ||
                otherSupporterSubscription.SubscriptionType == SubscriptionType.MonthlyOpenCollective)
            {
                Log.Information("Not removing Discord supporter because active OpenCollective sub - {discordUserId}",
                    discordSupporter.DiscordUserId);

                var notCancellingEmbed = new EmbedProperties().WithDescription(
                    $"Prevented removal of Discord supporter who also has active OpenCollective sub\n" +
                    $"{discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
            }
            else if (otherSupporterSubscription.SubscriptionType == SubscriptionType.Stripe &&
                     existingSupporter.SubscriptionType == SubscriptionType.Discord)
            {
                Log.Information("Not removing Discord supporter because active Stripe sub - {discordUserId}",
                    discordSupporter.DiscordUserId);

                var notCancellingEmbed = new EmbedProperties().WithDescription(
                    $"Prevented removal of Discord supporter who also has active Stripe sub\n" +
                    $"{discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
            }
            else if (otherSupporterSubscription.SubscriptionType == SubscriptionType.Discord &&
                     existingSupporter.SubscriptionType == SubscriptionType.Stripe)
            {
                Log.Information("Not removing Discord supporter because active Stripe sub - {discordUserId}",
                    discordSupporter.DiscordUserId);

                var notCancellingEmbed = new EmbedProperties().WithDescription(
                    $"Prevented removal of Discord supporter who also has active Stripe sub\n" +
                    $"{discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
            }
            else
            {
                Log.Information("Not removing Discord supporter because active other {otherType} sub - {discordUserId}",
                    otherSupporterSubscription.SubscriptionType, discordSupporter.DiscordUserId);

                var notCancellingEmbed = new EmbedProperties().WithDescription(
                    $"Prevented removal of Discord supporter who also has active {otherSupporterSubscription.SubscriptionType} sub\n" +
                    $"{discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
            }

            await ExpireSupporter(discordSupporter.DiscordUserId, existingSupporter, false);

            return true;
        }

        var activeStripeSupporter = await db.StripeSupporters
            .FirstOrDefaultAsync(w =>
                (w.PurchaserDiscordUserId == existingSupporter.DiscordUserId.Value && w.Type == StripeSupporterType.Supporter ||
                 w.GiftReceiverDiscordUserId == existingSupporter.DiscordUserId.Value) &&
                !w.EntitlementDeleted &&
                (!w.DateEnding.HasValue || w.DateEnding > DateTime.UtcNow));

        if (activeStripeSupporter != null)
        {
            Log.Information("Not removing Discord supporter because active Stripe purchase - {discordUserId}",
                discordSupporter.DiscordUserId);

            var notCancellingEmbed = new EmbedProperties().WithDescription(
                $"Prevented removal of Discord supporter who also has active Stripe purchase (source: {activeStripeSupporter.PurchaseSource})\n" +
                $"{discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>");
            await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });

            await ExpireSupporter(discordSupporter.DiscordUserId, existingSupporter, false);

            return true;
        }

        return false;
    }

    public async Task ActivateSupporterIfEligible(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var activeSupporter = await db.Supporters
            .AsQueryable()
            .FirstOrDefaultAsync(w =>
                w.DiscordUserId == discordUserId &&
                (w.SubscriptionType == SubscriptionType.Discord || w.SubscriptionType == SubscriptionType.Stripe ||
                 w.SubscriptionType == SubscriptionType.LifetimeOpenCollective ||
                 w.SubscriptionType == SubscriptionType.LifetimeStripeManual) &&
                w.Expired != true);

        if (activeSupporter == null)
        {
            return;
        }

        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);

        if (user == null || user.UserType != UserType.User)
        {
            return;
        }

        user.UserType = UserType.Supporter;
        db.Update(user);
        await db.SaveChangesAsync();

        await ModifyGuildRole(discordUserId);

        try
        {
            var supporterAuditLogChannel =
                WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

            var embed = new EmbedProperties().WithDescription(
                $"Activated supporter on login {discordUserId} - <@{discordUserId}>\n" +
                $"*User had an active subscription, but their .fmbot account didn't have supporter*");
            await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to send supporter activation audit log for {discordUserId}", discordUserId);
        }

        Log.Information("Activated supporter on login for {discordUserId}", discordUserId);
    }

    public async Task CheckIfDiscordSupportersHaveCorrectUserType()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var activeSupporters = await db.Supporters
            .AsQueryable()
            .Where(w =>
                w.DiscordUserId != null &&
                (w.SubscriptionType == SubscriptionType.Discord || w.SubscriptionType == SubscriptionType.Stripe ||
                 w.SubscriptionType == SubscriptionType.LifetimeOpenCollective ||
                 w.SubscriptionType == SubscriptionType.LifetimeStripeManual) &&
                w.Expired != true)
            .ToListAsync();

        var ids = activeSupporters.Select(s => s.DiscordUserId.Value).ToHashSet();
        var usersThatShouldHaveSupporter = await db.Users
            .Where(w => ids.Contains(w.DiscordUserId) && w.UserType == UserType.User)
            .ToListAsync();

        Log.Information(
            "Found {supporterCount} Discord supporters that should have supporter, but don't have the usertype",
            usersThatShouldHaveSupporter.Count);

        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var dbUser in usersThatShouldHaveSupporter)
        {
            var discordSupporter = activeSupporters.First(f => f.DiscordUserId == dbUser.DiscordUserId);

            Log.Information("Re-activating supporter (user was missing type) {discordUserId}",
                discordSupporter.DiscordUserId);

            await ReActivateSupporterUser(discordSupporter);
            await ModifyGuildRole(discordSupporter.DiscordUserId.Value);
            await RunFullUpdate(discordSupporter.DiscordUserId.Value);

            var embed = new EmbedProperties().WithDescription(
                $"Re-activated supporter {discordSupporter.DiscordUserId} - <@{discordSupporter.DiscordUserId}>\n" +
                $"*User had an active subscription, but their .fmbot account didn't have supporter*");
            await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

            Log.Information("Re-activated supporter (user was missing type) {discordUserId}",
                discordSupporter.DiscordUserId);
        }
    }

    public async Task CheckExpiredStripeSupporters(ulong? specificDiscordUserId = null)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        List<StripeSupporter> possiblyExpiredSupporters;
        if (specificDiscordUserId.HasValue)
        {
            var expiredDate = DateTime.UtcNow;

            possiblyExpiredSupporters = await db.StripeSupporters
                .Where(w =>
                    w.DateEnding.HasValue &&
                    w.DateEnding < expiredDate &&
                    !w.EntitlementDeleted &&
                    w.PurchaserDiscordUserId == specificDiscordUserId &&
                    w.Type == StripeSupporterType.Supporter)
                .ToListAsync();
        }
        else
        {
            var expiredDate = DateTime.UtcNow.AddDays(-1);
            possiblyExpiredSupporters = await db.StripeSupporters
                .Where(w =>
                    w.DateEnding.HasValue &&
                    w.DateEnding < expiredDate &&
                    !w.EntitlementDeleted)
                .ToListAsync();
        }

        Log.Information("Checking expired Stripe supporters - {count} expired",
            possiblyExpiredSupporters.Count);

        var supporterAuditLogChannel =
            WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);

        foreach (var existingStripeSupporter in possiblyExpiredSupporters)
        {
            var discordUserId = existingStripeSupporter.Type == StripeSupporterType.GiftedSupporter
                ? existingStripeSupporter.GiftReceiverDiscordUserId ?? existingStripeSupporter.PurchaserDiscordUserId
                : existingStripeSupporter.PurchaserDiscordUserId;

            var existingSupporters = await db.Supporters
                .Where(w => w.DiscordUserId == discordUserId &&
                            w.Expired != true)
                .ToListAsync();

            var existingSupporter = existingSupporters
                .FirstOrDefault(f => f.SubscriptionType == SubscriptionType.Stripe);

            var otherSupporterSubscription = existingSupporters
                .FirstOrDefault(f => f.SubscriptionType != SubscriptionType.Stripe);

            if (otherSupporterSubscription == null && existingSupporter != null)
            {
                var otherActiveStripeSupporter = await db.StripeSupporters
                    .FirstOrDefaultAsync(w =>
                        w.Id != existingStripeSupporter.Id &&
                        (w.PurchaserDiscordUserId == discordUserId && w.Type == StripeSupporterType.Supporter ||
                         w.GiftReceiverDiscordUserId == discordUserId) &&
                        !w.EntitlementDeleted &&
                        (!w.DateEnding.HasValue || w.DateEnding > DateTime.UtcNow));

                if (otherActiveStripeSupporter != null)
                {
                    Log.Information("Not removing Stripe supporter because another active Stripe purchase exists - {discordUserId}",
                        discordUserId);

                    var notCancellingEmbed = new EmbedProperties().WithDescription(
                        $"Prevented removal of Stripe supporter who also has another active Stripe purchase (source: {otherActiveStripeSupporter.PurchaseSource})\n" +
                        $"{discordUserId} - <@{discordUserId}>");
                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
                }
                else
                {
                    Log.Information("Removing Stripe supporter {discordUserId}", discordUserId);

                    var fmbotUser = await
                        db.Users.FirstOrDefaultAsync(f => f.DiscordUserId == discordUserId);

                    var hadImported = fmbotUser != null && fmbotUser.DataSource != DataSource.LastFm;

                    await ExpireSupporter(discordUserId, existingSupporter);
                    await ModifyGuildRole(discordUserId, false);
                    await RunFullUpdate(discordUserId);

                    var user = await this._client.Rest.GetUserAsync(discordUserId);
                    if (user != null)
                    {
                        await SendSupporterGoodbyeMessage(user, hadImported);
                    }

                    var embed = new EmbedProperties().WithDescription(
                        $"Removed Stripe supporter {discordUserId} - <@{discordUserId}>");
                    await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });

                    Log.Information("Removed Stripe supporter {discordUserId}", discordUserId);
                }
            }
            else if (otherSupporterSubscription != null)
            {
                Log.Information("Not removing Stripe supporter because active other {otherType} sub - {discordUserId}",
                    otherSupporterSubscription.SubscriptionType, discordUserId);

                var notCancellingEmbed = new EmbedProperties().WithDescription(
                    $"Prevented removal of Stripe supporter who also has active {otherSupporterSubscription.SubscriptionType} sub (entitlement is still deleted though)\n" +
                    $"{discordUserId} - <@{discordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
            }
            else
            {
                Log.Information("Not removing Stripe supporter because there is no main supporter? - {discordUserId}",
                    discordUserId);

                var notCancellingEmbed = new EmbedProperties().WithDescription(
                    $"Prevented removal of Stripe supporter that has no main supporter in the database, this should never happen but I'm adding this code anyway\n" +
                    $"{discordUserId} - <@{discordUserId}>");
                await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [notCancellingEmbed] });
            }

            var entitlements =
                await this._discordSkuService.GetRawEntitlementsFromDiscord(discordUserId: discordUserId);
            var entitlementToRemove = entitlements.FirstOrDefault(w => !w.EndsAt.HasValue && w.Deleted != true);
            if (entitlementToRemove != null)
            {
                Log.Information("Removing entitlement {entitlementId} from {discordUserId}", entitlementToRemove.Id,
                    discordUserId);
                await this._discordSkuService.RemoveEntitlement(entitlementId: entitlementToRemove.Id);
            }

            existingStripeSupporter.EntitlementDeleted = true;
            db.Update(existingStripeSupporter);
            await db.SaveChangesAsync();

            await Task.Delay(500);
        }
    }

    public async Task MigrateDiscordForSupporter(ulong oldDiscordUserId, ulong newDiscordUserId)
    {
        Log.Information("Migrating supporter from {oldDiscordUserId} to {newDiscordUserId}", oldDiscordUserId,
            newDiscordUserId);

        await using var db = await this._contextFactory.CreateDbContextAsync();

        var supporter = await db.Supporters
            .OrderBy(o => o.Expired ?? false)
            .ThenByDescending(o => o.Created)
            .FirstOrDefaultAsync(f => f.DiscordUserId == oldDiscordUserId);
        if (supporter != null)
        {
            supporter.Notes = supporter.SubscriptionType == SubscriptionType.Stripe || string.IsNullOrWhiteSpace(supporter.Notes)
                ? $"Migrated from {oldDiscordUserId} to {newDiscordUserId}"
                : $"{supporter.Notes} - Migrated from {oldDiscordUserId} to {newDiscordUserId}";
            supporter.DiscordUserId = newDiscordUserId;
            db.Update(supporter);
        }
        else
        {
            Log.Warning("No supporter record found while migrating from {oldDiscordUserId}", oldDiscordUserId);
        }

        await db.SaveChangesAsync();
        await Task.Delay(200);

        var oldUser = await db.Users.FirstOrDefaultAsync(f => f.DiscordUserId == oldDiscordUserId);
        if (oldUser != null)
        {
            if (oldUser.UserType == UserType.Supporter)
            {
                oldUser.UserType = UserType.User;
            }

            oldUser.DataSource = DataSource.LastFm;
            db.Update(oldUser);
        }

        await ModifyGuildRole(oldDiscordUserId, false);

        var newUser = await db.Users.FirstAsync(f => f.DiscordUserId == newDiscordUserId);
        if (newUser.UserType == UserType.User)
        {
            newUser.UserType = UserType.Supporter;
        }

        db.Update(newUser);

        if (supporter == null)
        {
            supporter = new Supporter
            {
                DiscordUserId = newDiscordUserId,
                Name = newUser.UserNameLastFM,
                Created = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
                Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
                Notes = $"Migrated from {oldDiscordUserId}, original supporter record was missing",
                SupporterMessagesEnabled = true,
                VisibleInOverview = true,
                SupporterType = SupporterType.User,
                SubscriptionType = await GetStripeSupporter(oldDiscordUserId) != null ? SubscriptionType.Stripe : null
            };

            await db.Supporters.AddAsync(supporter);
        }
        await ModifyGuildRole(newDiscordUserId);

        await db.SaveChangesAsync();
        await Task.Delay(200);

        if (supporter.SubscriptionType == SubscriptionType.Stripe)
        {
            var entitlements =
                await this._discordSkuService.GetRawEntitlementsFromDiscord(discordUserId: oldDiscordUserId);
            var entitlementToRemove = entitlements.FirstOrDefault(w => !w.EndsAt.HasValue && w.Deleted != true);
            if (entitlementToRemove != null)
            {
                Log.Information("Removing entitlement {entitlementId} from {oldDiscordUserId}", entitlementToRemove.Id,
                    oldDiscordUserId);
                await this._discordSkuService.RemoveEntitlement(entitlementId: entitlementToRemove.Id);
            }

            await this._discordSkuService.AddStripeEntitlement(newDiscordUserId);

            var stripeSupporter =
                await db.StripeSupporters.FirstOrDefaultAsync(f => f.PurchaserDiscordUserId == oldDiscordUserId);
            if (stripeSupporter != null)
            {
                stripeSupporter.PurchaserDiscordUserId = newDiscordUserId;

                if (!stripeSupporter.TimesTransferred.HasValue)
                {
                    stripeSupporter.TimesTransferred = 1;
                }
                else
                {
                    stripeSupporter.TimesTransferred++;
                }

                db.Update(stripeSupporter);

                await this._supporterLinkService.MigrateDiscordForStripeSupporterAsync(
                    new MigrateDiscordForStripeSupporterRequest
                    {
                        StripeCustomerId = stripeSupporter.StripeCustomerId,
                        StripeSubscriptionId = stripeSupporter.StripeSubscriptionId ?? "",
                        OldDiscordUserId = (long)oldDiscordUserId,
                        NewDiscordUserId = (long)newDiscordUserId,
                        OldLastFmUserName = oldUser?.UserNameLastFM ?? stripeSupporter.PurchaserLastFmUserName ?? "",
                        NewLastFmUserName = newUser.UserNameLastFM
                    });
            }
            else
            {
                Log.Warning("Stripe supporter doesnt have a stripe supporter in database - {discordUserId}",
                    oldDiscordUserId);
            }
        }

        await db.SaveChangesAsync();
        await Task.Delay(200);

        await RunFullUpdate(oldDiscordUserId);
        await RunFullUpdate(newDiscordUserId);

        var supporterAuditLogChannel = WebhookService.CreateWebhookClientFromUrl(this._botSettings.Bot.SupporterAuditLogWebhookUrl);
        var embed = new EmbedProperties().WithDescription(
            $"Moved supporter:\n" +
            $"- Old: {oldDiscordUserId} - <@{oldDiscordUserId}>\n" +
            $"- New: {newDiscordUserId} - <@{newDiscordUserId}>");
        await supporterAuditLogChannel.ExecuteAsync(new WebhookMessageProperties { Embeds = [embed] });
    }

    public async Task AddRoleToNewSupporters()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var dateFilter = DateTime.UtcNow.AddHours(-1);
        var newSupporters = await db.Supporters
            .AsQueryable()
            .Where(w =>
                w.DiscordUserId != null &&
                (w.SubscriptionType == SubscriptionType.Discord || w.SubscriptionType == SubscriptionType.Stripe) &&
                w.Expired != true &&
                w.Created >= dateFilter)
            .ToListAsync();

        foreach (var newSupporter in newSupporters)
        {
            await ModifyGuildRole(newSupporter.DiscordUserId.Value);
        }
    }

    public async Task<bool> ModifyGuildRole(ulong discordUserId, bool add = true)
    {
        var baseGuild = await this._client.GetGuildAsync(this._botSettings.Bot.BaseServerId);

        if (baseGuild != null)
        {
            try
            {
                var guildUser = await baseGuild.GetUserAsync(discordUserId);
                if (guildUser != null)
                {
                    var supporterRole = baseGuild.Roles.FirstOrDefault(x => x.Value.Name == "Supporter");

                    if (add && supporterRole.Key != 0)
                    {
                        if (guildUser.RoleIds.All(a => a != supporterRole.Key))
                        {
                            await guildUser.AddRoleAsync(supporterRole.Key, new RestRequestProperties
                            {
                                AuditLogReason = "Automated supporter integration"
                            });

                            Log.Information("Modifying supporter role succeeded for {id} - added", discordUserId);
                        }

                        return true;
                    }
                    else if (supporterRole.Key != 0)
                    {
                        await guildUser.RemoveRoleAsync(supporterRole.Key, new RestRequestProperties
                        {
                            AuditLogReason = "Automated supporter integration"
                        });

                        Log.Information("Modifying supporter role succeeded for {id} - removed", discordUserId);

                        return true;
                    }
                }
            }
            catch (RestException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                Log.Debug("Modifying supporter role skipped for {id} - not in base server", discordUserId);
            }
            catch (Exception e)
            {
                Log.Error(e, "Modifying supporter role failed for {id}", discordUserId);
            }
        }

        return false;
    }

    public async Task ModifyPremiumGuildRole(ulong discordUserId, bool add = true)
    {
        var baseGuild = await this._client.GetGuildAsync(this._botSettings.Bot.BaseServerId);

        if (baseGuild != null)
        {
            try
            {
                var guildUser = await baseGuild.GetUserAsync(discordUserId);
                if (guildUser != null)
                {
                    if (add)
                    {
                        if (guildUser.RoleIds.All(a => a != PremiumGuildPurchaserRoleId))
                        {
                            await guildUser.AddRoleAsync(PremiumGuildPurchaserRoleId, new RestRequestProperties
                            {
                                AuditLogReason = "Automated Premium server integration"
                            });

                            Log.Information("Modifying premium guild role succeeded for {id} - added", discordUserId);
                        }
                    }
                    else if (guildUser.RoleIds.Any(a => a == PremiumGuildPurchaserRoleId))
                    {
                        await guildUser.RemoveRoleAsync(PremiumGuildPurchaserRoleId, new RestRequestProperties
                        {
                            AuditLogReason = "Automated Premium server integration"
                        });

                        Log.Information("Modifying premium guild role succeeded for {id} - removed", discordUserId);
                    }
                }
            }
            catch (RestException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                Log.Debug("Modifying premium guild role skipped for {id} - not in base server", discordUserId);
            }
            catch (Exception e)
            {
                Log.Error(e, "Modifying premium guild role failed for {id}", discordUserId);
            }
        }
    }

    public async Task UpdatePremiumGuildPurchaserRoles()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var subscriptions = await db.PremiumGuildSubscriptions
            .AsNoTracking()
            .Where(w => w.PurchaserDiscordUserId != null)
            .ToListAsync();

        foreach (var purchaser in subscriptions.GroupBy(g => g.PurchaserDiscordUserId.Value))
        {
            var active = purchaser.Any(a => !a.EntitlementDeleted &&
                                            (a.DateEnding == null || a.DateEnding > DateTime.UtcNow.AddHours(-6)));

            await ModifyPremiumGuildRole(purchaser.Key, active);
        }
    }

    public async Task<bool> HasActivePremiumGuildPurchase(ulong discordUserId)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        var expiryCutoff = DateTime.UtcNow.AddHours(-6);
        return await db.PremiumGuildSubscriptions
            .AnyAsync(w => w.PurchaserDiscordUserId == discordUserId &&
                           !w.EntitlementDeleted &&
                           (w.DateEnding == null || w.DateEnding > expiryCutoff));
    }

    private async Task<Supporter> AddDiscordSupporter(ulong id, DiscordEntitlement entitlement)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == id);

        if (user == null)
        {
            Log.Warning("Someone who isn't registered in .fmbot just got a Discord subscription - ID {discordUserId}",
                id);
        }
        else
        {
            if (user.UserType == UserType.User)
            {
                user.UserType = UserType.Supporter;
            }

            db.Update(user);
        }

        var type = entitlement.StartsAt == null ? SubscriptionType.Stripe : SubscriptionType.Discord;

        var supporterToAdd = new Supporter
        {
            DiscordUserId = id,
            Name = user?.UserNameLastFM,
            Created = DateTime.SpecifyKind(entitlement.StartsAt ?? DateTime.UtcNow, DateTimeKind.Utc),
            Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc),
            LastPayment = entitlement.EndsAt,
            Notes = "Added through Discord Entitlements",
            SupporterMessagesEnabled = true,
            VisibleInOverview = true,
            SupporterType = SupporterType.User,
            SubscriptionType = type
        };

        await db.Supporters.AddAsync(supporterToAdd);
        await db.SaveChangesAsync();

        return supporterToAdd;
    }

    private async Task<Supporter> ReActivateSupporter(Supporter existingSupporter, DiscordEntitlement entitlement)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == existingSupporter.DiscordUserId.Value);

        if (user == null)
        {
            Log.Warning(
                "Someone who isn't registered in .fmbot just re-activated their Discord subscription - ID {discordUserId}",
                existingSupporter.DiscordUserId);
        }
        else
        {
            if (user.UserType == UserType.User)
            {
                user.UserType = UserType.Supporter;
            }

            db.Update(user);
        }

        existingSupporter.Expired = null;
        existingSupporter.SupporterMessagesEnabled = true;
        existingSupporter.VisibleInOverview = true;
        existingSupporter.LastPayment = entitlement.EndsAt;
        existingSupporter.Modified = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);

        db.Update(existingSupporter);
        await db.SaveChangesAsync();

        return existingSupporter;
    }

    private async Task<Supporter> ReActivateSupporterUser(Supporter supporter)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == supporter.DiscordUserId.Value);

        if (user == null)
        {
            Log.Warning(
                "Someone who isn't registered in .fmbot just re-activated their Discord subscription - ID {discordUserId}",
                supporter.DiscordUserId);
        }
        else
        {
            if (user.UserType == UserType.User)
            {
                user.UserType = UserType.Supporter;
            }

            db.Update(user);
        }

        await db.SaveChangesAsync();

        return supporter;
    }

    private async Task ExpireSupporter(ulong id, Supporter supporter, bool removeSupporterStatus = true)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == id);

        if (user == null)
        {
            Log.Warning(
                "Someone who isn't registered in .fmbot just cancelled their Discord subscription - ID {discordUserId}",
                id);
        }
        else if (removeSupporterStatus)
        {
            if (user.UserType == UserType.Supporter)
            {
                user.UserType = UserType.User;
            }

            if (user.DataSource != DataSource.LastFm)
            {
                user.DataSource = DataSource.LastFm;
                _ = Task.Run(() => this._indexService.RecalculateTopLists(user));
            }

            db.Update(user);
        }
        else
        {
            Log.Information(
                "Expiring Discord supporter without removing supporter status from account - ID {discordUserId}", id);
        }

        supporter.Expired = true;
        supporter.VisibleInOverview = false;
        supporter.SupporterMessagesEnabled = false;

        db.Update(supporter);

        await db.SaveChangesAsync();
    }

    private async Task RunFullUpdate(ulong id)
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        var user = await db.Users
            .AsQueryable()
            .FirstOrDefaultAsync(f => f.DiscordUserId == id);

        if (user != null)
        {
            _ = this._indexService.IndexUser(user);
        }
    }

    public async Task<IReadOnlyList<Supporter>> GetAllVisibleSupporters()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        return await db.Supporters
            .AsQueryable()
            .Where(w => w.VisibleInOverview)
            .Where(w => w.Expired != true)
            .OrderByDescending(o => o.Created)
            .ToListAsync();
    }

    public async Task<int> GetActiveSupporterCountAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Supporters
            .AsQueryable()
            .CountAsync(c => c.Expired != true);
    }

    public async Task<int> GetActiveDiscordSupporterCountAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Supporters
            .AsQueryable()
            .CountAsync(c => c.Expired != true && c.SubscriptionType == SubscriptionType.Discord);
    }

    public async Task<int> GetActiveStripeSupporterCountAsync()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();
        return await db.Supporters
            .AsQueryable()
            .CountAsync(c => c.Expired != true && c.SubscriptionType == SubscriptionType.Stripe);
    }

    public async Task<IReadOnlyList<Supporter>> GetAllSupporters()
    {
        await using var db = await this._contextFactory.CreateDbContextAsync();

        return await db.Supporters
            .AsQueryable()
            .OrderByDescending(o => o.Created)
            .ToListAsync();
    }

    public async Task<string> GetSupporterCheckoutLink(ulong discordUserId, string discordUserName,
        string lastFmUserName, string type,
        StripePricing pricing, StripeSupporter existingStripeSupporter = null, string source = "unknown",
        string userLocale = null)
    {
        var existingStripeCustomerId = "";
        if (existingStripeSupporter != null && existingStripeSupporter.PurchaserDiscordUserId == discordUserId)
        {
            existingStripeCustomerId = existingStripeSupporter.StripeCustomerId ?? "";
        }

        var priceId = pricing.MonthlyPriceId;
        if (type.Equals("yearly", StringComparison.OrdinalIgnoreCase))
        {
            priceId = pricing.YearlyPriceId;
        }

        if (type.Equals("lifetime", StringComparison.OrdinalIgnoreCase))
        {
            priceId = pricing.LifetimePriceId;
        }

        var url = await this._supporterLinkService.GetCheckoutLinkAsync(new CreateLinkOptions
        {
            DiscordUserId = (long)discordUserId,
            DiscordUserName = discordUserName ?? "",
            LastFmUserName = lastFmUserName,
            Type = type,
            ExistingCustomerId = existingStripeCustomerId,
            PriceId = priceId,
            Source = source,
            UserLocale = userLocale ?? ""
        });

        return url?.CheckoutLink;
    }

    public async Task<string> GetSupporterGiftCheckoutLink(ulong discordUserId, string discordUserName,
        string lastFmUserName,
        string priceId, string source, ulong giftReceiverDiscordUserId, string giftReceiverLastFmUserName,
        string existingStripeCustomerId = null, string userLocale = null)
    {
        var url = await this._supporterLinkService.GetCheckoutLinkAsync(new CreateLinkOptions
        {
            DiscordUserId = (long)discordUserId,
            DiscordUserName = discordUserName ?? "",
            LastFmUserName = lastFmUserName,
            Type = "GiftedSupporter",
            ExistingCustomerId = existingStripeCustomerId ?? "",
            PriceId = priceId,
            Source = source,
            GiftReceiverDiscordUserId = (long)giftReceiverDiscordUserId,
            GiftReceiverLastFmUserName = giftReceiverLastFmUserName ?? "",
            UserLocale = userLocale ?? ""
        });

        return url?.CheckoutLink;
    }

    public async Task<string> GetSupporterLifetimePromoCheckoutLink(ulong discordUserId, string discordUserName,
        string lastFmUserName,
        string priceId, string existingCustomerId = null)
    {
        var url = await this._supporterLinkService.GetCheckoutLinkAsync(new CreateLinkOptions
        {
            DiscordUserId = (long)discordUserId,
            DiscordUserName = discordUserName ?? "",
            LastFmUserName = lastFmUserName,
            Type = "lifetime-promo",
            ExistingCustomerId = existingCustomerId ?? "",
            PriceId = priceId,
            Source = "lifetime-promo"
        });

        return url?.CheckoutLink;
    }

    public async Task<string> GetSupporterManageLink(StripeSupporter stripeSupporter)
    {
        var url = await this._supporterLinkService.GetManageLinkAsync(new GetManageLinkOptions
        {
            StripeCustomerId = stripeSupporter.StripeCustomerId
        });

        return url?.ManageLink;
    }

    public async Task<CreateLinkReply> GetPremiumGuildCheckoutLink(ulong discordUserId, string discordUserName,
        string lastFmUserName,
        string type, ulong discordGuildId, string guildName, StripePricing pricing, string existingCustomerId = null,
        string source = "unknown", string userLocale = null)
    {
        var priceId = type.Equals("yearly", StringComparison.OrdinalIgnoreCase)
            ? pricing.YearlyPriceId
            : pricing.MonthlyPriceId;

        return await this._supporterLinkService.GetCheckoutLinkAsync(new CreateLinkOptions
        {
            DiscordUserId = (long)discordUserId,
            DiscordUserName = discordUserName ?? "",
            LastFmUserName = lastFmUserName ?? "",
            Type = $"premiumserver-{type}",
            ExistingCustomerId = existingCustomerId ?? "",
            PriceId = priceId,
            Source = source,
            DiscordGuildId = (long)discordGuildId,
            GuildName = guildName ?? "",
            UserLocale = userLocale ?? ""
        });
    }

    public async Task<string> GetPremiumGuildManageLink(PremiumGuildSubscription subscription, string flowType)
    {
        var url = await this._supporterLinkService.GetPremiumGuildManageLinkAsync(new GetPremiumGuildManageLinkOptions
        {
            StripeCustomerId = subscription.StripeCustomerId,
            StripeSubscriptionId = subscription.StripeSubscriptionId,
            FlowType = flowType
        });

        return url?.ManageLink;
    }

    public async Task<string> GetStripeCustomerPortalLink(string stripeCustomerId)
    {
        var url = await this._supporterLinkService.GetManageLinkAsync(new GetManageLinkOptions
        {
            StripeCustomerId = stripeCustomerId
        });

        return url?.ManageLink;
    }
}

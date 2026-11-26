using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Fergun.Interactive;
using FMBot.Bot.Attributes;
using FMBot.Bot.Builders;
using FMBot.Bot.Extensions;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Bot.Interfaces;
using FMBot.Bot.Services;
using FMBot.Domain.Models;
using NetCord;
using NetCord.Rest;
using NetCord.Services.Commands;
using NetCord.Services.ComponentInteractions;
using FMBot.Domain.Enums;

namespace FMBot.Bot.Interactions;

public class StaticInteractions(
    UserService userService,
    StaticBuilders staticBuilders,
    HelpBuilders helpBuilders,
    SupporterService supporterService,
    InteractiveService interactivity,
    IPrefixService prefixService)
    : ComponentInteractionModule<ComponentInteractionContext>
{
    private static readonly FrozenSet<string> NonCommandSources =
        new[] { "rulespromo", "embedpromo", "goodbye-resubscribe" }.ToFrozenSet();

    [ComponentInteraction(InteractionConstants.SupporterLinks.GetPurchaseButtons)]
    [UserSessionRequired]
    public async Task SupporterButtonsWithSource(string newResponse, string expandWithPerks, string showExpandButton,
        string source)
    {
        try
        {
            var clickedMessage = (this.Context.Interaction as MessageComponentInteraction)?.Message;
            var isNewResponse = newResponse.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                clickedMessage == null ||
                                !clickedMessage.Flags.HasFlag(MessageFlags.Ephemeral);
            if (isNewResponse)
            {
                this.Context.DeferInBackground(MessageFlags.Ephemeral);
            }
            else
            {
                this.Context.DeferUpdateInBackground();
            }

            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
            var response = await staticBuilders.SupporterButtons(new ContextModel(this.Context, contextUser),
                expandWithPerks.Equals("true", StringComparison.OrdinalIgnoreCase),
                showExpandButton.Equals("true", StringComparison.OrdinalIgnoreCase),
                userLocale: this.Context.Interaction.UserLocale, source: source);

            if (isNewResponse)
            {
                await this.Context.SendResponse(interactivity, response, userService, true);
            }
            else
            {
                await this.Context.UpdateInteractionEmbed(response, interactivity);
            }

            await this.Context.LogCommandUsedAsync(response, userService,
                flowCommand: isNewResponse && !NonCommandSources.Contains(source) ? "getsupporter" : null);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }

    [ComponentInteraction(InteractionConstants.SupporterLinks.GetPurchaseLink)]
    [UserSessionRequired]
    public async Task GetSupporterLink(string type, string source)
    {
        try
        {
            await this.Context.Interaction.SendResponseAsync(
                InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
            var existingStripeSupporter = await supporterService.GetStripeSupporter(contextUser.DiscordUserId);

            var pricing =
                await supporterService.GetPricing(this.Context.Interaction.UserLocale,
                    existingStripeSupporter?.Currency);

            var link = await supporterService.GetSupporterCheckoutLink(this.Context.User.Id,
                this.Context.User.Username, contextUser.UserNameLastFM, type, pricing, existingStripeSupporter,
                source, this.Context.Interaction.UserLocale);

            var localizer = Localizer.ForGuild(this.Context.Interaction.GuildId, discordLocale: this.Context.Interaction.GuildLocale);
            var embed = new EmbedProperties();
            embed.WithColor(DiscordConstants.InformationColorBlue);
            var description = new StringBuilder();
            description.AppendLine(localizer.Translate("supporter.checkout.clickLink"));
            if (type == "yearly")
            {
                description.AppendLine($"-# {localizer.Translate("supporter.checkout.summaryYearly", ("price", pricing.YearlyPriceString))}");
            }
            else if (type == "lifetime")
            {
                description.AppendLine($"-# {localizer.Translate("supporter.checkout.summaryLifetime", ("price", pricing.LifetimePriceString))}");
            }
            else
            {
                description.AppendLine($"-# {localizer.Translate("supporter.checkout.summaryMonthly", ("price", pricing.MonthlyPriceString))}");
            }

            if (SupporterService.IsSupporter(contextUser.UserType))
            {
                embed.AddField(localizer.Translate("supporter.checkout.noteTitle"),
                    localizer.Translate("supporter.checkout.alreadySupporter"));
            }

            var components = SupporterService.BuildCheckoutComponents(
                localizer.Translate("supporter.checkout.completePurchase"), link, description);
            embed.WithDescription(description.ToString());

            await this.Context.Interaction.ModifyResponseAsync(m =>
            {
                m.Embeds = [embed];
                m.Components = components;
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok },
                userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: false);
        }
    }

    [ComponentInteraction(InteractionConstants.SupporterLinks.GetLifetimePromoLink)]
    [UserSessionRequired]
    public async Task GetLifetimePromoLink(string currency)
    {
        try
        {
            await Context.Interaction.SendResponseAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= InteractionConstants.SupporterLinks.LifetimePromoEndsAt)
            {
                await this.Context.Interaction.ModifyResponseAsync(m => m.Content = "This offer has ended.");
                return;
            }

            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
            var existingStripeSupporter = await supporterService.GetStripeSupporter(contextUser.DiscordUserId);

            var link = await supporterService.GetSupporterLifetimePromoCheckoutLink(
                this.Context.User.Id,
                this.Context.User.Username,
                contextUser.UserNameLastFM,
                InteractionConstants.SupporterLinks.LifetimePromoPriceId,
                existingStripeSupporter?.PurchaserDiscordUserId == contextUser.DiscordUserId
                    ? existingStripeSupporter.StripeCustomerId
                    : null);

            var embed = new EmbedProperties();
            embed.WithColor(DiscordConstants.InformationColorBlue);
            var description = new StringBuilder();
            description.AppendLine("**Click the unique link below to purchase lifetime supporter!**");
            description.AppendLine("-# One-time payment — lifetime access to all supporter perks");

            if (SupporterService.IsSupporter(contextUser.UserType))
            {
                var existingSupporter = await supporterService.GetSupporter(contextUser.DiscordUserId);

                if (existingSupporter is { SubscriptionType: SubscriptionType.Discord } &&
                    existingSupporter.Expired != true)
                {
                    embed.AddField("⚠️ Note",
                        "We can't automatically cancel Discord subscriptions. Please cancel your subscription yourself after purchasing.");
                }
                else if (existingStripeSupporter is { Type: StripeSupporterType.Supporter, EntitlementDeleted: false } &&
                         !string.IsNullOrWhiteSpace(existingStripeSupporter.StripeSubscriptionId))
                {
                    embed.AddField("Note",
                        "After purchase your subscription will automatically be cancelled and converted into lifetime.");
                }
            }

            var components = SupporterService.BuildCheckoutComponents("Complete purchase", link, description);
            embed.WithDescription(description.ToString());

            await this.Context.Interaction.ModifyResponseAsync(m =>
            {
                m.Embeds = [embed];
                m.Components = components;
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: false);
        }
    }

    [ComponentInteraction($"{InteractionConstants.SupporterLinks.ManageOverview}")]
    [UserSessionRequired]
    public async Task GetManageOverview()
    {
        var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
        var existingSupporter = await supporterService.GetSupporter(contextUser.DiscordUserId);

        var embed = new EmbedProperties();
        embed.WithColor(DiscordConstants.InformationColorBlue);
        var manageDescription = new StringBuilder();

        if (SupporterService.IsSupporter(contextUser.UserType))
        {
            if (existingSupporter != null)
            {
                if (existingSupporter.SubscriptionType == SubscriptionType.Discord)
                {
                    manageDescription.AppendLine(
                        "To manage your subscription, go to your Discord settings and then 'Subscriptions'. At the moment this is only available on Discord desktop and browser, not on mobile. ");
                }
                else if (existingSupporter.SubscriptionType == SubscriptionType.MonthlyOpenCollective ||
                         existingSupporter.SubscriptionType == SubscriptionType.YearlyOpenCollective)
                {
                    manageDescription.AppendLine(
                        "Go to [OpenCollective](https://opencollective.com/) and sign in with the email you used during purchase. After signing in go to 'Manage Contributions' where you can change your subscription.");
                }
                else if (existingSupporter.SubscriptionType == SubscriptionType.Stripe)
                {
                    var stripeSupporter = await supporterService.GetStripeSupporter(contextUser.DiscordUserId);
                    if (stripeSupporter != null && string.IsNullOrWhiteSpace(stripeSupporter.StripeSubscriptionId))
                    {
                        manageDescription.AppendLine(
                            "You have lifetime supporter! If you still have an active subscription running, you can cancel it through the [Stripe customer portal](https://billing.stripe.com/p/login/3cs7ww1tR6ay6t28ww).");
                    }
                    else
                    {
                        manageDescription.AppendLine(
                            "To manage your subscription, go to the [Stripe customer portal](https://billing.stripe.com/p/login/3cs7ww1tR6ay6t28ww) and authenticate with the email you used during purchase.");
                    }
                }
                else
                {
                    manageDescription.AppendLine(
                        "You have lifetime supporter, so there is nothing to manage. Enjoy your supporter! <a:msn_dancing_banana:887595947025133569>");
                }
            }
        }
        else
        {
            manageDescription.AppendLine(
                "You currently don't have an active supporter subscription.");
        }

        embed.AddField("Managing your subscription", manageDescription.ToString());

        if (existingSupporter != null)
        {
            var existingSupporterDescription = new StringBuilder();

            var created = DateTime.SpecifyKind(existingSupporter.Created, DateTimeKind.Utc);
            var createdValue = ((DateTimeOffset)created).ToUnixTimeSeconds();
            existingSupporterDescription.AppendLine($"Activation date: <t:{createdValue}:D>");

            if (existingSupporter.LastPayment.HasValue)
            {
                var lastPayment = DateTime.SpecifyKind(existingSupporter.LastPayment.Value, DateTimeKind.Utc);
                var lastPaymentValue = ((DateTimeOffset)lastPayment).ToUnixTimeSeconds();

                if (existingSupporter.SubscriptionType != SubscriptionType.Discord)
                {
                    existingSupporterDescription.AppendLine($"Last payment: <t:{lastPaymentValue}:D>");
                }
                else
                {
                    existingSupporterDescription.AppendLine($"Expiry date: <t:{lastPaymentValue}:D>");
                }
            }
            else if (existingSupporter.SubscriptionType == SubscriptionType.Discord)
            {
                existingSupporterDescription.AppendLine($"Expiry date: Unknown.");
            }

            if (existingSupporter.SubscriptionType.HasValue)
            {
                existingSupporterDescription.AppendLine(
                    $"Subscription type: `{Enum.GetName(existingSupporter.SubscriptionType.Value)}`");
            }

            if (!string.Equals(contextUser.UserNameLastFM, existingSupporter.Name, StringComparison.OrdinalIgnoreCase))
            {
                existingSupporterDescription.AppendLine(
                    $"Name: **{StringExtensions.Sanitize(existingSupporter.Name)}**");
            }

            embed.AddField("Your details", existingSupporterDescription.ToString());
        }

        await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
            .WithEmbeds([embed])
            .WithFlags(MessageFlags.Ephemeral)));
        await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
    }

    [ComponentInteraction(InteractionConstants.SupporterLinks.GetManageLink)]
    [UserSessionRequired]
    public async Task GetManageLink()
    {
        try
        {
            await this.Context.Interaction.SendResponseAsync(
                InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

            var stripeSupporter = await supporterService.GetStripeSupporter(this.Context.User.Id);
            var stripeManageLink = await supporterService.GetSupporterManageLink(stripeSupporter);

            var embed = new EmbedProperties();
            embed.WithDescription($"**Click the unique link below to manage your supporter.**");
            embed.WithColor(DiscordConstants.InformationColorBlue);

            var components = new ActionRowProperties()
                .WithButton("Manage subscription", url: stripeManageLink, emote: EmojiProperties.Standard("⭐"));

            await this.Context.Interaction.ModifyResponseAsync(m =>
            {
                m.Embeds = [embed];
                m.Components = [components];
            });

            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok },
                userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: false);
        }
    }

    [ComponentInteraction("gift-supporter-purchase")]
    public async Task HandleGiftPurchase(string duration, string recipientId)
    {
        await Context.Interaction.SendResponseAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

        var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
        var recipientDiscordId = ulong.Parse(recipientId);

        var recipientUser = await userService.GetUserAsync(recipientDiscordId);
        if (recipientUser == null)
        {
            await Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                .WithContent("❌ Could not find recipient user.")
                .WithFlags(MessageFlags.Ephemeral));
            return;
        }

        var existingStripeSupporter = await supporterService.GetStripeSupporter(this.Context.User.Id);
        var pricing = await supporterService.GetPricing(this.Context.Interaction.UserLocale,
            existingStripeSupporter?.Currency, StripeSupporterType.GiftedSupporter);
        var priceId = duration switch
        {
            "quarterly" => pricing.QuarterlyPriceId,
            "yearly" => pricing.YearlyPriceId,
            "twoyear" => pricing.TwoYearPriceId,
            "lifetime" => pricing.LifetimePriceId,
            _ => null
        };
        var summary = duration switch
        {
            "quarterly" => pricing.QuarterlySummary,
            "yearly" => pricing.YearlySummary,
            "twoyear" => pricing.TwoYearSummary,
            "lifetime" => pricing.LifetimeSummary,
            _ => null
        };

        if (string.IsNullOrEmpty(priceId))
        {
            await Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                .WithContent("❌ Error while attempting to create checkout, please contact support.")
                .WithFlags(MessageFlags.Ephemeral));
            return;
        }

        try
        {
            var checkoutLink = await supporterService.GetSupporterGiftCheckoutLink(
                this.Context.User.Id,
                this.Context.User.Username,
                contextUser?.UserNameLastFM ?? "",
                priceId,
                $"gift-{duration}",
                recipientDiscordId,
                recipientUser.UserNameLastFM,
                existingStripeSupporter?.PurchaserDiscordUserId == this.Context.User.Id
                    ? existingStripeSupporter.StripeCustomerId
                    : null,
                this.Context.Interaction.UserLocale);

            if (string.IsNullOrEmpty(checkoutLink))
            {
                await Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                    .WithContent("❌ Could not create checkout link. Please try again later.")
                    .WithFlags(MessageFlags.Ephemeral));
                return;
            }

            var description = new StringBuilder();
            description.AppendLine(
                $"**Click the unique link below to complete your gift purchase for {recipientUser.UserNameLastFM}**");
            description.AppendLine($"-# {summary}");
            var components = SupporterService.BuildCheckoutComponents("Complete purchase", checkoutLink, description);
            var embed = new EmbedProperties()
                .WithDescription(description.ToString())
                .WithColor(DiscordConstants.InformationColorBlue);

            await Context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                .WithEmbeds([embed])
                .WithComponents(components)
                .WithFlags(MessageFlags.Ephemeral));
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
        }
        catch (Exception ex)
        {
            await this.Context.HandleCommandException(ex, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.LaunchActivity)]
    public async Task LaunchActivity()
    {
        try
        {
            await RespondAsync(InteractionCallback.LaunchActivity);
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.Ok }, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }

    [ComponentInteraction(InteractionConstants.Faq.Overview)]
    public async Task FaqOverviewSelected()
    {
        try
        {
            var response = staticBuilders.FaqOverview();

            await this.Context.UpdateInteractionEmbed(response, interactivity);
            await this.Context.LogCommandUsedAsync(response, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }

    [ComponentInteraction(InteractionConstants.Faq.OverviewNew)]
    public async Task FaqOverviewNewResponse()
    {
        try
        {
            var response = staticBuilders.FaqOverview();

            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithComponents(response.GetComponentsV2())
                .WithFlags(MessageFlags.IsComponentsV2 | MessageFlags.Ephemeral)));
            await this.Context.LogCommandUsedAsync(response, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }

    [ComponentInteraction(InteractionConstants.Faq.Category)]
    public async Task FaqCategorySelected(string categoryId, string newResponse)
    {
        try
        {
            var response = staticBuilders.FaqCategoryResponse(categoryId);

            if (newResponse.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                    .WithComponents(response.GetComponentsV2())
                    .WithFlags(MessageFlags.IsComponentsV2 | MessageFlags.Ephemeral)));
            }
            else
            {
                await this.Context.UpdateInteractionEmbed(response, interactivity);
            }

            await this.Context.LogCommandUsedAsync(response, userService,
                commandOptions: new Dictionary<string, string> { { "category", categoryId } });
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }

    [ComponentInteraction(InteractionConstants.Faq.Question)]
    public async Task FaqQuestionSelected(string categoryId, string questionId)
    {
        try
        {
            var response = staticBuilders.FaqQuestionResponse(categoryId, questionId);

            await this.Context.UpdateInteractionEmbed(response, interactivity);
            await this.Context.LogCommandUsedAsync(response, userService,
                commandOptions: new Dictionary<string, string> { { "category", categoryId }, { "question", questionId } });
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }

    [ComponentInteraction(InteractionConstants.Help.CategoryMenu)]
    public async Task HelpCategorySelected(string mode)
    {
        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var selected = stringMenuInteraction.Data.SelectedValues.FirstOrDefault();

        if (string.IsNullOrEmpty(selected))
        {
            return;
        }

        await RenderHelp(mode, selected == "overview" ? "overview" : selected == "all" ? "all" : "category", selected);
    }

    [ComponentInteraction(InteractionConstants.Help.CommandMenu)]
    public async Task HelpCommandSelected(string mode, string category, string page)
    {
        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var selected = stringMenuInteraction.Data.SelectedValues.FirstOrDefault();

        if (string.IsNullOrEmpty(selected))
        {
            return;
        }

        await RenderHelp(mode, "command", selected);
    }

    [ComponentInteraction(InteractionConstants.Help.Navigate)]
    public async Task HelpNavigate(string mode, string view, string argument)
    {
        await RenderHelp(mode, view, argument);
    }

    private async Task RenderHelp(string mode, string view, string argument)
    {
        try
        {
            var helpMode = HelpBuilders.ParseMode(mode);
            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
            var context = new ContextModel(this.Context, contextUser)
            {
                Prefix = prefixService.GetPrefix(this.Context.Interaction.GuildId)
            };

            var response = view switch
            {
                "category" when Enum.TryParse<CommandCategory>(argument, true, out var category) =>
                    helpBuilders.Category(context, category, helpMode),
                "command" => helpBuilders.Resolve(context, argument, helpMode),
                "all" => helpBuilders.AllCommands(context, helpMode, int.TryParse(argument, out var page) ? page : 1),
                _ => helpBuilders.Overview(context, helpMode)
            };

            await this.Context.UpdateInteractionEmbed(response, interactivity);
            await this.Context.LogCommandUsedAsync(response, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService, deferFirst: true);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Fergun.Interactive;
using FMBot.Bot.Attributes;
using FMBot.Bot.Builders;
using FMBot.Bot.Extensions;
using FMBot.Bot.Factories;
using FMBot.Bot.Interfaces;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Bot.Services;
using FMBot.Bot.Services.Guild;
using FMBot.Bot.Services.WhoKnows;
using FMBot.Domain;
using FMBot.Domain.Attributes;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;
using Microsoft.Extensions.Options;
using NetCord;
using NetCord.Rest;
using NetCord.Services.Commands;
using NetCord.Services.ComponentInteractions;

namespace FMBot.Bot.Interactions;

public class GuildSettingInteractions(
    GuildService guildService,
    IPrefixService prefixService,
    GuildSettingBuilder guildSettingBuilder,
    PremiumSettingBuilder premiumSettingBuilder,
    GuildBuilders guildBuilders,
    GuildDisabledCommandService guildDisabledCommandService,
    ChannelToggledCommandService channelToggledCommandService,
    CommandService<CommandContext> commandService,
    DisabledChannelService disabledChannelService,
    CrownService crownService,
    AutopostBuilders autopostBuilders,
    UserService userService,
    InteractiveService interactivity,
    IOptions<BotSettings> botSettings)
    : ComponentInteractionModule<ComponentInteractionContext>
{
    private readonly BotSettings _botSettings = botSettings.Value;

    [ComponentInteraction(InteractionConstants.SetPrefix)]
    [ServerStaffOnly]
    public async Task SetPrefixButton()
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateSetPrefixModal($"{InteractionConstants.SetPrefixModal}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.SetFmbotActivityThreshold)]
    [ServerStaffOnly]
    public async Task SetFmbotActivityThresholdButton()
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateSetFmbotActivityThresholdModal($"{InteractionConstants.SetFmbotActivityThresholdModal}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.SetCrownActivityThreshold)]
    [ServerStaffOnly]
    public async Task SetCrownActivityThresholdButton()
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateSetCrownActivityThresholdModal($"{InteractionConstants.SetCrownActivityThresholdModal}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.SetCrownMinPlaycount)]
    [ServerStaffOnly]
    public async Task SetCrownMinPlaycountButton()
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateSetCrownMinPlaycountModal($"{InteractionConstants.SetCrownMinPlaycountModal}:{message.Id}")));
    }

    private static ulong? ParseCategoryId(string categoryId)
    {
        return ulong.TryParse(categoryId, out var parsed) && parsed != 0 ? parsed : null;
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandAdd)]
    [ServerStaffOnly]
    public async Task AddDisabledChannelCommandButton(string channelId, string categoryId)
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateAddDisabledChannelCommandModal(
                $"{InteractionConstants.ToggleCommand.ToggleCommandAddModal}:{channelId}:{categoryId}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandRemove)]
    [ServerStaffOnly]
    public async Task RemoveDisabledChannelCommandButton(string channelId, string categoryId)
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateRemoveDisabledChannelCommandModal(
                $"{InteractionConstants.ToggleCommand.ToggleCommandRemoveModal}:{channelId}:{categoryId}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleGuildCommandAdd)]
    [ServerStaffOnly]
    public async Task AddDisabledGuildCommandButton()
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateAddDisabledGuildCommandModal($"{InteractionConstants.ToggleCommand.ToggleGuildCommandAddModal}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleGuildCommandRemove)]
    [ServerStaffOnly]
    public async Task RemoveDisabledGuildCommandButton()
    {
        var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
        if (message == null)
        {
            return;
        }

        await RespondAsync(InteractionCallback.Modal(
            ModalFactory.CreateRemoveDisabledGuildCommandModal($"{InteractionConstants.ToggleCommand.ToggleGuildCommandRemoveModal}:{message.Id}")));
    }

    [ComponentInteraction(InteractionConstants.SetPrefixModal)]
    public async Task SetPrefix(string messageId)
    {
        var newPrefix = this.Context.GetModalValue("new_prefix");

        if (newPrefix == this._botSettings.Bot.Prefix)
        {
            await guildService.SetGuildPrefixAsync(this.Context.Guild, null);
            prefixService.StorePrefix(null, this.Context.Guild.Id);
        }
        else if (newPrefix.Contains('/') || newPrefix.Contains('*') || newPrefix.Contains('|') ||
                 newPrefix.Contains('`') || newPrefix.Contains('#') || newPrefix.Contains('_') ||
                 newPrefix.Contains('~') || newPrefix.Contains('@'))
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithContent("Prefix contains disallowed characters. Please try a different prefix.")
                .WithFlags(MessageFlags.Ephemeral)));
            return;
        }
        else
        {
            await guildService.SetGuildPrefixAsync(this.Context.Guild, newPrefix);
            prefixService.StorePrefix(newPrefix, this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.General);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.SetFmbotActivityThresholdModal)]
    public async Task SetFmbotActivityThreshold(string messageId)
    {
        var amount = this.Context.GetModalValue("amount");

        if (!int.TryParse(amount, out var result) || result < 2 || result > 999)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithContent("Please enter a valid number between `2` and `999`.")
                .WithFlags(MessageFlags.Ephemeral)));
            return;
        }

        await guildService.SetFmbotActivityThresholdDaysAsync(this.Context.Guild, result);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.MemberFilters);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.SetCrownActivityThresholdModal)]
    public async Task SetCrownActivityThreshold(string messageId)
    {
        var amount = this.Context.GetModalValue("amount");

        if (!int.TryParse(amount, out var result) || result < 2 || result > 999)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithContent("Please enter a valid number between `2` and `999`.")
                .WithFlags(MessageFlags.Ephemeral)));
            return;
        }

        await guildService.SetCrownActivityThresholdDaysAsync(this.Context.Guild, result);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.Crowns);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.SetCrownMinPlaycountModal)]
    public async Task SetCrownMinPlaycount(string messageId)
    {
        var amount = this.Context.GetModalValue("amount");

        if (!int.TryParse(amount, out var result) || result < 2 || result > 10000)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithContent("Please enter a valid number between `2` and `10000`.")
                .WithFlags(MessageFlags.Ephemeral)));
            return;
        }

        await guildService.SetMinimumCrownPlaycountThresholdAsync(this.Context.Guild, result);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.Crowns);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandAddModal)]
    public async Task AddDisabledChannelCommand(string channelId, string categoryId, string messageId)
    {
        var command = this.Context.GetModalValue("command");
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);

            await guildService.DisableChannelCommandsAsync(selectedChannel, guild.GuildId,
                new List<string> { ResolveCommandName(command) }, this.Context.Guild.Id);

            await channelToggledCommandService.ReloadToggledCommands(this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context), parsedChannelId, parsedCategoryId);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandRemoveModal)]
    public async Task RemoveDisabledChannelCommand(string channelId, string categoryId, string messageId)
    {
        var command = this.Context.GetModalValue("command");
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            await guildService.EnableChannelCommandsAsync(selectedChannel, ResolveCommandNames(command),
                this.Context.Guild.Id);

            await channelToggledCommandService.ReloadToggledCommands(this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context), parsedChannelId, parsedCategoryId);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleGuildCommandAddModal)]
    public async Task AddDisabledGuildCommand(string messageId)
    {
        var command = this.Context.GetModalValue("command");

        await guildService.AddGuildDisabledCommandAsync(this.Context.Guild, ResolveCommandName(command));
        GuildDisabledCommandService.StoreDisabledCommands((await guildService.GetGuildAsync(this.Context.Guild.Id)).DisabledCommands, this.Context.Guild.Id);

        var response = await guildSettingBuilder.ToggleGuildCommand(new ContextModel(this.Context), this.Context.User);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleGuildCommandRemoveModal)]
    public async Task RemoveDisabledGuildCommand(string messageId)
    {
        var command = this.Context.GetModalValue("command");

        await guildService.RemoveGuildDisabledCommandsAsync(this.Context.Guild, ResolveCommandNames(command));
        GuildDisabledCommandService.StoreDisabledCommands((await guildService.GetGuildAsync(this.Context.Guild.Id)).DisabledCommands, this.Context.Guild.Id);

        var response = await guildSettingBuilder.ToggleGuildCommand(new ContextModel(this.Context), this.Context.User);
        await this.Context.UpdateMessageEmbed(response, messageId);
    }

    [ComponentInteraction(InteractionConstants.GuildMembers)]
    [UsernameSetRequired]
    [RequiresIndex]
    [GuildOnly]
    public async Task MemberOverviewAsync()
    {
        try
        {
            var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
            var selectedValue = stringMenuInteraction.Data.SelectedValues[0];

            if (!Enum.TryParse(selectedValue, out GuildViewType viewType))
            {
                return;
            }

            var message = (this.Context.Interaction as MessageComponentInteraction)?.Message;
            if (message == null)
            {
                return;
            }

            this.Context.DeferUpdateInBackground();
            var disableButtonsTask = this.Context.DisableButtonsAndMenus().ObserveFaults();

            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
            var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);

            var response =
                await guildBuilders.MemberOverviewAsync(new ContextModel(this.Context, contextUser), guild,
                    viewType);

            await disableButtonsTask;
            await this.Context.UpdateInteractionEmbed(response, interactivity, false);
            await this.Context.LogCommandUsedAsync(response, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.Settings.ServerSection)]
    [ServerStaffOnly]
    public async Task OpenServerSettingsSection(string sectionStr, string discordUserIdStr)
    {
        try
        {
            if (!ulong.TryParse(discordUserIdStr, out var ownerDiscordId) ||
                !int.TryParse(sectionStr, out var sectionId) ||
                !Enum.IsDefined(typeof(GuildSettingSection), sectionId))
            {
                return;
            }

            if (!await SettingsPanelAccessAllowed(ownerDiscordId))
            {
                return;
            }

            var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context),
                (GuildSettingSection)sectionId);

            await this.Context.UpdateInteractionEmbed(response);
            await this.Context.LogCommandUsedAsync(response, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.Settings.ServerHome)]
    [ServerStaffOnly]
    public async Task OpenServerSettingsHome(string discordUserIdStr)
    {
        try
        {
            if (!ulong.TryParse(discordUserIdStr, out var ownerDiscordId) ||
                !await SettingsPanelAccessAllowed(ownerDiscordId))
            {
                return;
            }

            var contextUser = await userService.GetUserSettingsAsync(this.Context.User);
            var context = new ContextModel(this.Context, contextUser);

            var availableTabs = await guildSettingBuilder.GetAvailableSettingsTabs(context);
            var response = await guildSettingBuilder.GetGuildSettings(context,
                this.Context.Interaction.AppPermissions, availableTabs);

            await this.Context.UpdateInteractionEmbed(response);
            await this.Context.LogCommandUsedAsync(response, userService);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.Settings.ServerSettingOpen)]
    [ServerStaffOnly]
    public async Task OpenServerSetting(string settingStr, string discordUserIdStr)
    {
        try
        {
            if (!ulong.TryParse(discordUserIdStr, out var ownerDiscordId) ||
                !int.TryParse(settingStr, out var settingId) ||
                !Enum.IsDefined(typeof(GuildSetting), settingId))
            {
                return;
            }

            if (!await SettingsPanelAccessAllowed(ownerDiscordId))
            {
                return;
            }

            await OpenSubSetting((GuildSetting)settingId);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.GuildSetting)]
    [ServerStaffOnly]
    public async Task GetGuildSetting()
    {
        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            return;
        }

        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var setting = stringMenuInteraction.Data.SelectedValues[0].Replace("gs-", "");

        if (!Enum.TryParse(setting.Replace("view-", "").Replace("set-", ""), out GuildSetting guildSetting))
        {
            return;
        }

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context),
            GuildSettingBuilder.GetSectionForSetting(guildSetting));

        await this.Context.UpdateInteractionEmbed(response);
        await this.Context.LogCommandUsedAsync(response, userService);
    }

    private async Task<bool> SettingsPanelAccessAllowed(ulong ownerDiscordId)
    {
        if (this.Context.User.Id != ownerDiscordId)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithContent("Only the user who opened these settings can use them.")
                .WithFlags(MessageFlags.Ephemeral)));
            return false;
        }

        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            await this.Context.LogCommandUsedAsync(
                new ResponseModel { CommandResponse = CommandResponse.NoPermission }, userService);
            return false;
        }

        return true;
    }

    private async Task OpenSubSetting(GuildSetting guildSetting)
    {
        var userSettings = await userService.GetUserSettingsAsync(this.Context.User);
        var context = new ContextModel(this.Context, userSettings);

        ResponseModel response;
        switch (guildSetting)
        {
            case GuildSetting.WhoKnowsBlockedUsers:
                response = await guildSettingBuilder.BlockedUsersAsync(context);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: true);
                break;
            case GuildSetting.CrownBlockedUsers:
                response = await guildSettingBuilder.BlockedUsersAsync(context, true);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: true);
                break;
            case GuildSetting.CrownSeeder:
                response = await guildSettingBuilder.CrownSeeder(context);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: false);
                break;
            case GuildSetting.DisabledCommands:
                response = await guildSettingBuilder.ToggleChannelCommand(context, this.Context.Channel.Id);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: false);
                break;
            case GuildSetting.DisabledGuildCommands:
                response = await guildSettingBuilder.ToggleGuildCommand(context);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: false);
                break;
            case GuildSetting.ServerShortcuts:
                response = PremiumSettingBuilder.GuildShortcutsPremiumRequired(context) ??
                           await premiumSettingBuilder.ListGuildShortcutsAsync(context);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: false);
                break;
            case GuildSetting.ServerAutoposts:
                response = await autopostBuilders.Overview(context);
                await this.Context.SendResponse(interactivity, response, userService, ephemeral: false);
                break;
            case GuildSetting.BotBranding:
                if (!PublicProperties.PremiumServers.ContainsKey(this.Context.Guild.Id))
                {
                    response = PremiumSettingBuilder.PremiumServerRequired("botbranding-settings",
                        "**Custom bot branding** gives .fmbot a custom avatar and look in this server.");
                }
                else
                {
                    response = await premiumSettingBuilder.BotBranding(context);
                }

                await this.Context.SendResponse(interactivity, response, userService, ephemeral: false);
                break;
            default:
                response = await guildSettingBuilder.ServerSettingsSection(context,
                    GuildSettingBuilder.GetSectionForSetting(guildSetting));
                await this.Context.UpdateInteractionEmbed(response);
                break;
        }

        await this.Context.LogCommandUsedAsync(response, userService,
            flowCommand: GetSubSettingFlowTarget(guildSetting));
    }

    private static string GetSubSettingFlowTarget(GuildSetting guildSetting)
    {
        return guildSetting switch
        {
            GuildSetting.WhoKnowsBlockedUsers => "blockedusers",
            GuildSetting.CrownBlockedUsers => "crownblockedusers",
            GuildSetting.CrownSeeder => "crownseeder",
            GuildSetting.DisabledCommands => "togglecommand",
            GuildSetting.DisabledGuildCommands => "toggleservercommand",
            GuildSetting.ServerShortcuts => "servershortcuts",
            GuildSetting.ServerAutoposts => "autoposts",
            GuildSetting.BotBranding => "botbranding",
            _ => null
        };
    }

    [ComponentInteraction(InteractionConstants.RunCrownseeder)]
    [ServerStaffOnly]
    public async Task RunCrownSeeder()
    {
        var response = GuildSettingBuilder.CrownSeederRunning(new ContextModel(this.Context));
        await this.Context.UpdateInteractionEmbed(response);

        var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);

        var guildCrowns = await crownService.GetAllCrownsForGuild(guild.GuildId);

        var amountOfCrownsSeeded = await crownService.SeedCrownsForGuild(guild, guildCrowns);

        response = await guildSettingBuilder.CrownSeederDone(new ContextModel(this.Context),
            amountOfCrownsSeeded);
        await this.Context.UpdateInteractionEmbed(response, defer: false);
        await this.Context.LogCommandUsedAsync(response, userService);
    }

    [ComponentInteraction(InteractionConstants.SetCrownSeederSchedule)]
    [ServerStaffOnly]
    public async Task SetCrownSeederSchedule()
    {
        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.NoPermission }, userService);
            return;
        }

        if (!PublicProperties.PremiumServers.ContainsKey(this.Context.Guild.Id))
        {
            var premiumRequiredResponse = PremiumSettingBuilder.PremiumServerRequired("crownseeder",
                "**Automatic crownseeder** seeds server's crowns automatically on a schedule. Schedule it daily, weekly or monthly.");
            await this.Context.SendResponse(interactivity, premiumRequiredResponse, userService, true);
            await this.Context.LogCommandUsedAsync(premiumRequiredResponse, userService);
            return;
        }

        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var selectedValues = stringMenuInteraction.Data.SelectedValues;

        try
        {
            if (selectedValues.Count > 0 && Enum.TryParse(selectedValues[0], out AutomaticCrownSeeder schedule))
            {
                await guildService.SetAutomaticCrownSeederAsync(this.Context.Guild, schedule);
            }
            else
            {
                await guildService.SetAutomaticCrownSeederAsync(this.Context.Guild, null);
            }

            var response = await guildSettingBuilder.CrownSeeder(new ContextModel(this.Context));
            await this.Context.UpdateInteractionEmbed(response);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.RemovePrefix)]
    [ServerStaffOnly]
    public async Task RemovePrefix()
    {
        await guildService.SetGuildPrefixAsync(this.Context.Guild, null);
        prefixService.StorePrefix(null, this.Context.Guild.Id);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.General);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.FmGuildSettingType)]
    [ServerStaffOnly]
    public async Task SetGuildEmbedType()
    {
        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.NoPermission }, userService);
            return;
        }

        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var selectedValues = stringMenuInteraction.Data.SelectedValues;

        try
        {
            if (selectedValues.Count > 0 && Enum.TryParse(selectedValues[0], out FmEmbedType embedType))
            {
                await guildService.ChangeGuildSettingAsync(this.Context.Guild, embedType);
            }
            else
            {
                await guildService.ChangeGuildSettingAsync(this.Context.Guild, null);
            }

            var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context),
                GuildSettingSection.General, showForcedFmType: true);

            await this.Context.UpdateInteractionEmbed(response);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.GuildLanguageSetting)]
    [ServerStaffOnly]
    public async Task SetGuildLanguage()
    {
        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.NoPermission }, userService);
            return;
        }

        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var selectedValues = stringMenuInteraction.Data.SelectedValues;

        try
        {
            if (selectedValues.Count > 0 && Enum.TryParse(selectedValues[0], out Language language))
            {
                await guildService.SetGuildLanguageAsync(this.Context.Guild, language);
                LocalizationService.StoreGuildLanguage(this.Context.Guild.Id, language);
            }
            else
            {
                await guildService.SetGuildLanguageAsync(this.Context.Guild, null);
                LocalizationService.RemoveGuildLanguage(this.Context.Guild.Id);
            }

            var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.General);

            await this.Context.UpdateInteractionEmbed(response);
        }
        catch (Exception e)
        {
            await this.Context.HandleCommandException(e, userService);
        }
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandChannelFmType)]
    [ServerStaffOnly]
    public async Task SetChannelEmbedType(string channelId, string categoryId)
    {
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.NoPermission }, userService);
            return;
        }

        var stringMenuInteraction = (StringMenuInteraction)this.Context.Interaction;
        var selectedValues = stringMenuInteraction.Data.SelectedValues;

        var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);
        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            if (selectedValues.Count > 0 && Enum.TryParse(selectedValues[0], out FmEmbedType embedType))
            {
                await guildService.SetChannelEmbedType(selectedChannel, guild.GuildId, embedType,
                    this.Context.Guild.Id);
            }
            else
            {
                await guildService.SetChannelEmbedType(selectedChannel, guild.GuildId, null, this.Context.Guild.Id);
            }
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context),
            parsedChannelId, parsedCategoryId, this.Context.User);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandRecommendedChannel)]
    [ServerStaffOnly]
    public async Task SetRecommendedAlternativeChannels(string channelId, string categoryId)
    {
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        if (!await guildSettingBuilder.UserIsAllowed(new ContextModel(this.Context)))
        {
            await guildSettingBuilder.UserNotAllowedResponse(this.Context);
            await this.Context.LogCommandUsedAsync(new ResponseModel { CommandResponse = CommandResponse.NoPermission }, userService);
            return;
        }

        var entityMenuInteraction = (EntityMenuInteraction)this.Context.Interaction;
        var selectedValues = entityMenuInteraction.Data.SelectedValues;

        var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);
        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            await guildService.SetRecommendedAlternativeChannels(selectedChannel, guild.GuildId,
                selectedValues.Count > 0 ? selectedValues.ToArray() : null, this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context),
            parsedChannelId, parsedCategoryId, this.Context.User);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.RemoveFmbotActivityThreshold)]
    [ServerStaffOnly]
    public async Task RemoveFmbotActivityThreshold()
    {
        await guildService.SetFmbotActivityThresholdDaysAsync(this.Context.Guild, null);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.MemberFilters);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.RemoveCrownActivityThreshold)]
    [ServerStaffOnly]
    public async Task RemoveCrownActivityThreshold()
    {
        await guildService.SetCrownActivityThresholdDaysAsync(this.Context.Guild, null);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.Crowns);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.RemoveCrownMinPlaycount)]
    [ServerStaffOnly]
    public async Task RemoveCrownMinPlaycount()
    {
        await guildService.SetMinimumCrownPlaycountThresholdAsync(this.Context.Guild, null);

        var response = await guildSettingBuilder.ServerSettingsSection(new ContextModel(this.Context), GuildSettingSection.Crowns);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandPickChannel)]
    [ServerStaffOnly]
    public async Task ToggleChannelCommandPickChannel()
    {
        var entityMenuInteraction = (EntityMenuInteraction)this.Context.Interaction;
        var selectedChannelId = entityMenuInteraction.Data.SelectedValues.FirstOrDefault();

        if (selectedChannelId == 0)
        {
            return;
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context),
            selectedChannelId, null, this.Context.User);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandClear)]
    [ServerStaffOnly]
    public async Task ClearDisabledChannelCommand(string channelId, string categoryId)
    {
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            await guildService.ClearDisabledChannelCommandsAsync(selectedChannel, this.Context.Guild.Id);

            await channelToggledCommandService.ReloadToggledCommands(this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context),
            parsedChannelId, parsedCategoryId, this.Context.User);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandDisableAll)]
    [ServerStaffOnly]
    public async Task DisableChannel(string channelId, string categoryId)
    {
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        var guild = await guildService.GetGuildAsync(this.Context.Guild.Id);
        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            await guildService.DisableChannelAsync(selectedChannel, guild.GuildId, this.Context.Guild.Id);
            await disabledChannelService.ReloadDisabledChannels(this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context),
            parsedChannelId, parsedCategoryId, this.Context.User);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleCommandEnableAll)]
    [ServerStaffOnly]
    public async Task EnableChannel(string channelId, string categoryId)
    {
        var parsedChannelId = ulong.Parse(channelId);
        var parsedCategoryId = ParseCategoryId(categoryId);

        var selectedChannel = GuildSettingBuilder.GetChannelOrThread(this.Context.Guild, parsedChannelId);

        if (selectedChannel != null)
        {
            await guildService.EnableChannelAsync(selectedChannel, this.Context.Guild.Id);
            await disabledChannelService.ReloadDisabledChannels(this.Context.Guild.Id);
        }

        var response = await guildSettingBuilder.ToggleChannelCommand(new ContextModel(this.Context),
            parsedChannelId, parsedCategoryId, this.Context.User);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCommand.ToggleGuildCommandClear)]
    [ServerStaffOnly]
    public async Task ClearGuildDisabledCommands()
    {
        await guildService.ClearGuildDisabledCommandAsync(this.Context.Guild);
        await guildDisabledCommandService.ReloadDisabledCommands(this.Context.Guild.Id);

        var response =
            await guildSettingBuilder.ToggleGuildCommand(new ContextModel(this.Context), this.Context.User);

        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCrowns.Enable)]
    [ServerStaffOnly]
    public async Task EnableCrowns()
    {
        var response = await guildSettingBuilder.ToggleCrowns(new ContextModel(this.Context), false);
        await this.Context.UpdateInteractionEmbed(response);
    }

    [ComponentInteraction(InteractionConstants.ToggleCrowns.Disable)]
    [ServerStaffOnly]
    public async Task DisableCrowns()
    {
        var response = await guildSettingBuilder.ToggleCrowns(new ContextModel(this.Context), true);
        await this.Context.UpdateInteractionEmbed(response);
    }

    private string ResolveCommandName(string input)
    {
        var searchResult = commandService.Search(input);
        return searchResult.IsSuccess ? searchResult.Command.Aliases[0] : input.ToLower();
    }

    private List<string> ResolveCommandNames(string input)
    {
        var searchResult = commandService.Search(input);
        return searchResult.IsSuccess ? searchResult.Command.Aliases.ToList() : new List<string> { input.ToLower() };
    }
}

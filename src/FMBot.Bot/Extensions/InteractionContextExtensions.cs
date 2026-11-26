using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Fergun.Interactive;
using FMBot.Bot.Models;
using FMBot.Bot.Resources;
using FMBot.Bot.Services;
using FMBot.Bot.Services.Guild;
using FMBot.Domain;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using NetCord;
using NetCord.Rest;
using NetCord.Services;
using NetCord.Services.ApplicationCommands;
using NetCord.Services.ComponentInteractions;
using Serilog;
using NetCord.Gateway;

namespace FMBot.Bot.Extensions;

public static class InteractionContextExtensions
{
    private static readonly ConditionalWeakTable<Interaction, Task> PendingDefers = new();

    private static EmojiProperties ToEmojiProperties(EmojiReference emoji)
    {
        if (emoji == null)
            return null;

        return emoji.Id.HasValue
            ? EmojiProperties.Custom(emoji.Id.Value)
            : EmojiProperties.Standard(emoji.Name);
    }

    extension(ApplicationCommandContext context)
    {
        private void LogCommandUsed(CommandResponse commandResponse = CommandResponse.Ok)
        {
            var commandName = context.Interaction switch
            {
                SlashCommandInteraction slashCommand => SlashCommandCanonicalNames.Resolve(slashCommand.Data.Name),
                UserCommandInteraction userCommand => userCommand.Data.Name,
                MessageCommandInteraction messageCommand => messageCommand.Data.Name,
                _ => null
            };

            var responseTimeMs = (long)(DateTimeOffset.UtcNow - Snowflake.Timestamp(context.Interaction.Id)).TotalMilliseconds;

            var logger = context.Interaction switch
            {
                UserCommandInteraction userCommand => Log.ForContext("targetUserId", userCommand.Data.TargetUser?.Id),
                MessageCommandInteraction messageCommand => Log.ForContext("targetMessageId", messageCommand.Data.TargetMessage?.Id),
                _ => Log.Logger
            };
            logger = logger
                .ForContext("userLocale", context.Interaction.UserLocale)
                .ForContext("guildLocale", context.Interaction.GuildLocale);

            if (context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall))
            {
                logger.Information(
                    "SlashCommandUsed: {discordUserName} / {discordUserId} | UserApp | {commandResponse} | {responseTimeMs}ms | {messageContent}",
                    context.User?.Username, context.User?.Id, commandResponse, responseTimeMs, commandName);
            }
            else
            {
                logger.Information(
                    "SlashCommandUsed: {discordUserName} / {discordUserId} | {guildName} / {guildId} | {commandResponse} | {responseTimeMs}ms | {messageContent}",
                    context.User?.Username, context.User?.Id, context.Guild?.Name, context.Guild?.Id, commandResponse,
                    responseTimeMs, commandName);
            }

            PublicProperties.UsedCommandsResponses.TryAdd(context.Interaction.Id, commandResponse);
        }

        public async Task LogCommandUsedAsync(ResponseModel response,
            UserService userService,
            string commandName = null)
        {
            // 1. Serilog logging + in-memory dictionary
            context.LogCommandUsed(response.CommandResponse);

            // 2. Database storage - always happens
            var resolvedCommandName = commandName ?? context.Interaction switch
            {
                SlashCommandInteraction slashCommand => SlashCommandCanonicalNames.Resolve(slashCommand.Data.Name),
                UserCommandInteraction userCommand => userCommand.Data.Name,
                MessageCommandInteraction messageCommand => messageCommand.Data.Name,
                _ => null
            };

            var type = context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                       !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall)
                ? UserInteractionType.SlashCommandUser
                : UserInteractionType.SlashCommandGuild;

            Dictionary<string, string> options = null;
            if (context.Interaction is SlashCommandInteraction slashCommandInteraction)
            {
                options = new Dictionary<string, string>();
                foreach (var option in slashCommandInteraction.Data.Options)
                {
                    options.Add(option.Name, option.Value);
                }

                if (options.Count == 0)
                {
                    options = null;
                }
            }
            else if (context.Interaction is UserCommandInteraction { Data.TargetUser: not null } userCommandInteraction)
            {
                options = new Dictionary<string, string>
                {
                    { "user", userCommandInteraction.Data.TargetUser.Id.ToString() }
                };
            }
            else if (context.Interaction is MessageCommandInteraction { Data.TargetMessage: not null } messageCommandInteraction)
            {
                options = new Dictionary<string, string>
                {
                    { "message", messageCommandInteraction.Data.TargetMessage.Id.ToString() }
                };
            }

            await userService.InsertAndCompleteInteractionAsync(
                context.Interaction.Id,
                context.User.Id,
                resolvedCommandName,
                response.CommandResponse,
                context.Guild?.Id,
                context.Channel?.Id,
                type,
                commandOptions: options,
                referencedMusic: response.ReferencedMusic);
        }
    }

    extension(ComponentInteractionContext context)
    {
        private void LogCommandUsed(CommandResponse commandResponse = CommandResponse.Ok)
        {
            var commandName = context.Interaction switch
            {
                MessageComponentInteraction messageComponent => FlowCommands.GetBaseId(messageComponent.Data?.CustomId),
                ModalInteraction modalInteraction => FlowCommands.GetBaseId(modalInteraction.Data?.CustomId),
                _ => null
            };

            var responseTimeMs = (long)(DateTimeOffset.UtcNow - Snowflake.Timestamp(context.Interaction.Id)).TotalMilliseconds;

            var logger = Log
                .ForContext("userLocale", context.Interaction.UserLocale)
                .ForContext("guildLocale", context.Interaction.GuildLocale);

            if (context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall))
            {
                logger.Information(
                    "ComponentUsed: {discordUserName} / {discordUserId} | UserApp | {commandResponse} | {responseTimeMs}ms | {messageContent}",
                    context.User?.Username, context.User?.Id, commandResponse, responseTimeMs, commandName);
            }
            else
            {
                logger.Information(
                    "ComponentUsed: {discordUserName} / {discordUserId} | {guildName} / {guildId} | {commandResponse} | {responseTimeMs}ms | {messageContent}",
                    context.User?.Username, context.User?.Id, context.Guild?.Name, context.Guild?.Id, commandResponse,
                    responseTimeMs, commandName);
            }

            PublicProperties.UsedCommandsResponses.TryAdd(context.Interaction.Id, commandResponse);
        }

        public async Task LogCommandUsedAsync(ResponseModel response,
            UserService userService,
            string commandName = null,
            string flowCommand = null,
            Dictionary<string, string> commandOptions = null)
        {
            // 1. Serilog logging + in-memory dictionary
            context.LogCommandUsed(response.CommandResponse);

            // 2. Database storage - always happens
            string customIdBase = null;
            ulong? hostMessageId = null;
            if (context.Interaction is MessageComponentInteraction messageComponent)
            {
                customIdBase = FlowCommands.GetBaseId(messageComponent.Data?.CustomId);
                hostMessageId = messageComponent.Message?.Id;
            }
            else if (context.Interaction is ModalInteraction modalInteraction)
            {
                customIdBase = FlowCommands.GetBaseId(modalInteraction.Data?.CustomId);
                hostMessageId = modalInteraction.Message?.Id;
            }

            var flowTarget = flowCommand ?? (customIdBase == null
                ? null
                : FlowCommands.Targets.GetValueOrDefault(customIdBase));

            var type = context.Interaction is ModalInteraction
                ? UserInteractionType.Modal
                : flowTarget != null
                    ? UserInteractionType.FlowCommand
                    : UserInteractionType.Component;

            if (flowTarget != null)
            {
                Statistics.FlowCommandsExecuted
                    .WithLabels(flowTarget, customIdBase ?? "unknown", response.CommandResponse.ToString())
                    .Inc();
            }

            await userService.InsertAndCompleteInteractionAsync(
                context.Interaction.Id,
                context.User.Id,
                commandName ?? customIdBase,
                response.CommandResponse,
                context.Guild?.Id,
                context.Channel?.Id,
                type,
                commandContent: flowTarget,
                commandOptions: commandOptions,
                referencedMusic: response.ReferencedMusic,
                hostMessageId: hostMessageId);
        }

        public string GetModalValue(string customId)
        {
            if (context.Interaction is not ModalInteraction modal)
                return null;

            // In NetCord, modal TextInput components are wrapped in Label containers
            return modal.Data.Components
                .OfType<Label>()
                .Select(l => l.Component)
                .OfType<TextInput>()
                .FirstOrDefault(t => string.Equals(t.CustomId, customId, StringComparison.OrdinalIgnoreCase))
                ?.Value;
        }

        public IReadOnlyList<Attachment> GetModalFiles(string customId)
        {
            if (context.Interaction is not ModalInteraction modal)
                return [];

            return modal.Data.Components
                .OfType<Label>()
                .Select(l => l.Component)
                .OfType<FileUpload>()
                .FirstOrDefault(f => string.Equals(f.CustomId, customId, StringComparison.OrdinalIgnoreCase))
                ?.Attachments ?? [];
        }

        public string GetModalMenuValue(string customId)
        {
            if (context.Interaction is not ModalInteraction modal)
                return null;

            return modal.Data.Components
                .OfType<Label>()
                .Select(l => l.Component)
                .OfType<StringMenu>()
                .FirstOrDefault(m => string.Equals(m.CustomId, customId, StringComparison.OrdinalIgnoreCase))
                ?.SelectedValues
                ?.FirstOrDefault();
        }

        public IReadOnlyList<string> GetModalMenuValues(string customId)
        {
            if (context.Interaction is not ModalInteraction modal)
                return [];

            return modal.Data.Components
                .OfType<Label>()
                .Select(l => l.Component)
                .OfType<StringMenu>()
                .FirstOrDefault(m => string.Equals(m.CustomId, customId, StringComparison.OrdinalIgnoreCase))
                ?.SelectedValues ?? [];
        }

        public string GetModalRadioValue(string customId)
        {
            if (context.Interaction is not ModalInteraction modal)
                return null;

            return modal.Data.Components
                .OfType<Label>()
                .Select(l => l.Component)
                .OfType<RadioGroup>()
                .FirstOrDefault(r => string.Equals(r.CustomId, customId, StringComparison.OrdinalIgnoreCase))
                ?.SelectedValue;
        }

        public IReadOnlyList<string> GetModalCheckboxValues(string customId)
        {
            if (context.Interaction is not ModalInteraction modal)
                return [];

            return modal.Data.Components
                .OfType<Label>()
                .Select(l => l.Component)
                .OfType<CheckboxGroup>()
                .FirstOrDefault(c => string.Equals(c.CustomId, customId, StringComparison.OrdinalIgnoreCase))
                ?.CheckedValues ?? [];
        }
    }

    public static async Task HandleCommandException(this IInteractionContext context, Exception exception,
        UserService userService, string message = null, bool sendReply = true, bool deferFirst = false)
    {
        var referenceId = CommandContextExtensions.GenerateRandomCode();

        var commandName = context.Interaction switch
        {
            SlashCommandInteraction slashCommand => SlashCommandCanonicalNames.Resolve(slashCommand.Data.Name),
            UserCommandInteraction userCommand => userCommand.Data.Name,
            MessageComponentInteraction messageComponent => messageComponent.Data?.CustomId,
            ModalInteraction modalInteraction => modalInteraction.Data?.CustomId,
            _ => "Interaction"
        };

        var displayCommandName = context.Interaction is SlashCommandInteraction typedSlashCommand
            ? typedSlashCommand.Data.Name
            : commandName?.Split(':')[0];

        Log.Error(exception,
            "InteractionUsed: Error {referenceId} | {discordUserName} / {discordUserId} | {guildName} / {guildId} | {commandResponse} ({message}) | {messageContent}",
            referenceId, context.Interaction.User?.Username, context.Interaction.User?.Id, context.Interaction.Guild?.Name,
            context.Interaction.Guild?.Id, CommandResponse.Error, message, commandName);

        var hadPendingDefer = false;
        var deferCompleted = true;
        try
        {
            hadPendingDefer = await context.EnsureDeferCompleted();
        }
        catch (Exception deferException)
        {
            deferCompleted = false;
            Log.Warning(deferException,
                "InteractionUsed: background deferral failed for {commandName}, skipping error reply {referenceId}",
                commandName, referenceId);
        }

        if (sendReply && deferCompleted)
        {
            if (deferFirst && !hadPendingDefer)
            {
                try
                {
                    await context.Interaction.SendResponseAsync(
                        InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
                }
                catch (RestException restException) when (restException.Error?.Code == 40060)
                {
                    Log.Warning("InteractionUsed: interaction already acknowledged before error reply for {commandName} {referenceId}",
                        commandName, referenceId);
                }
            }

            if (exception?.Message != null &&
                exception.Message.Contains("Missing Permissions", StringComparison.OrdinalIgnoreCase))
            {
                if (context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType
                        .UserInstall) &&
                    !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType
                        .GuildInstall))
                {
                    await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                        .WithContent(
                            "Error while replying: You are missing permissions, so the bot can't reply to your commands.\n" +
                            "Make sure you have permission to 'Embed links' and 'Attach Images'")
                        .WithFlags(MessageFlags.Ephemeral));
                }
                else
                {
                    await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                        .WithContent("Error while replying: The bot is missing permissions.\n" +
                                     "Make sure it has permission to 'Embed links' and 'Attach Images'")
                        .WithFlags(MessageFlags.Ephemeral));
                }
            }
            else
            {
                await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                    .WithContent(
                        $"Sorry, something went wrong while trying to process `{displayCommandName}`. Please try again later.\n" +
                        $"*Reference id: `{referenceId}`*")
                    .WithFlags(MessageFlags.Ephemeral));
            }
        }

        if (userService != null)
        {
            var interactionId = context.Interaction.Id;
            _ = Task.Run(async () =>
            {
                await userService.UpdateCommandInteractionAsync(
                    interactionId,
                    commandResponse: CommandResponse.Error,
                    errorReference: referenceId);
            });
        }
    }

    extension(IInteractionContext context)
    {
        public void DeferInBackground(MessageFlags? flags = null)
        {
            context.StartBackgroundDefer(InteractionCallback.DeferredMessage(flags), nameof(DeferInBackground));
        }

        public void DeferUpdateInBackground()
        {
            context.StartBackgroundDefer(InteractionCallback.DeferredModifyMessage, nameof(DeferUpdateInBackground));
        }

        private void StartBackgroundDefer(InteractionCallbackProperties callback, string caller)
        {
            var interaction = context.Interaction;
            if (PendingDefers.TryGetValue(interaction, out _))
            {
                return;
            }

            var timer = Stopwatch.StartNew();
            var deferTask = interaction.SendResponseAsync(callback);

            _ = deferTask.ContinueWith(t =>
            {
                Statistics.InteractionDeferDuration
                    .WithLabels(t.IsFaulted ? "error" : "ok")
                    .Observe(timer.Elapsed.TotalSeconds);

                if (t.IsFaulted)
                {
                    Log.Warning(t.Exception?.GetBaseException(),
                        "{Caller}: deferral failed for interaction {interactionId}", caller, interaction.Id);
                }
            }, TaskContinuationOptions.ExecuteSynchronously);

            PendingDefers.Add(interaction, deferTask);
        }

        public Task WaitForPendingDefer()
        {
            return context.EnsureDeferCompleted();
        }

        private async Task<bool> EnsureDeferCompleted()
        {
            if (!PendingDefers.TryGetValue(context.Interaction, out var deferTask))
            {
                return false;
            }

            if (deferTask != null)
            {
                await deferTask;
            }

            PendingDefers.Remove(context.Interaction);
            return true;
        }

        public async Task SendResponse(InteractiveService interactiveService, ResponseModel response, UserService userService, bool ephemeral = false,
            ResponseModel extraResponse = null)
        {
            response.PrepareErrorGraph();
            if (await context.EnsureDeferCompleted())
            {
                if (response.ResponseType == ResponseType.SupporterRequired)
                {
                    await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                        .WithContent(
                            "This feature requires .fmbot supporter status. Use `/getsupporter` for more information.")
                        .WithFlags(MessageFlags.Ephemeral));
                }
                else
                {
                    await context.SendFollowUpResponse(interactiveService, response, userService, ephemeral);
                    if (extraResponse != null)
                    {
                        await context.SendFollowUpResponse(interactiveService, extraResponse, null, ephemeral);
                    }
                }

                return;
            }

            var embeds = new[] { response.Embed };
            if (extraResponse != null)
            {
                embeds = [response.Embed, extraResponse.Embed];
            }

            ulong? interactionResponseId = null;
            RestMessage responseMessage = null;
            var flags = ephemeral ? MessageFlags.Ephemeral : (MessageFlags?)null;

            switch (response.ResponseType)
            {
                case ResponseType.Text:
                    var text = await context.Interaction.SendResponseAsync(InteractionCallback.Message(
                        new InteractionMessageProperties()
                            .WithContent(response.Text)
                            .WithAllowedMentions(AllowedMentionsProperties.None)
                            .WithFlags(flags)
                            .WithComponents(response.GetMessageComponents())), withResponse: true);
                    interactionResponseId = text?.Interaction.ResponseMessageId;
                    responseMessage = text?.Resource?.Message;
                    break;
                case ResponseType.Embed:
                    var embedMessage = new InteractionMessageProperties()
                        .WithEmbeds(embeds)
                        .WithFlags(flags)
                        .WithComponents(response.GetMessageComponents());
                    if (response.Stream != null)
                    {
                        embedMessage.AddAttachments(new AttachmentProperties(response.FileName, response.Stream));
                    }

                    var embed = await context.Interaction.SendResponseAsync(InteractionCallback.Message(embedMessage),
                        withResponse: true);
                    interactionResponseId = embed?.Interaction.ResponseMessageId;
                    responseMessage = embed?.Resource?.Message;

                    if (response.Stream != null)
                    {
                        await response.Stream.DisposeAsync();
                    }

                    break;
                case ResponseType.ComponentsV2:
                    var componentsV2Flags = ephemeral
                        ? MessageFlags.IsComponentsV2 | MessageFlags.Ephemeral
                        : MessageFlags.IsComponentsV2;
                    var componentsV2Message = new InteractionMessageProperties()
                        .WithComponents(response.GetComponentsV2())
                        .WithFlags(componentsV2Flags)
                        .WithAllowedMentions(AllowedMentionsProperties.None);
                    if (response.Stream != null)
                    {
                        componentsV2Message.AddAttachments(new AttachmentProperties(response.FileName, response.Stream)
                            .WithDescription(response.FileDescription));
                    }

                    var componentsv2 = await context.Interaction.SendResponseAsync(
                        InteractionCallback.Message(componentsV2Message), withResponse: true);
                    interactionResponseId = componentsv2?.Interaction.ResponseMessageId;
                    responseMessage = componentsv2?.Resource?.Message;

                    if (response.Stream != null)
                    {
                        await response.Stream.DisposeAsync();
                    }

                    break;
                case ResponseType.ImageWithEmbed:
                    response.FileName =
                        StringExtensions.ReplaceInvalidChars(response.FileName);
                    var imageWithEmbed = await context.Interaction.SendResponseAsync(InteractionCallback.Message(
                        new InteractionMessageProperties()
                            .AddAttachments(new AttachmentProperties(
                                response.Spoiler ? $"SPOILER_{response.FileName}" : response.FileName,
                                response.Stream).WithDescription(response.FileDescription))
                            .WithEmbeds([response.Embed])
                            .WithFlags(flags)
                            .WithComponents(response.GetMessageComponents())), withResponse: true);
                    interactionResponseId = imageWithEmbed?.Interaction.ResponseMessageId;
                    responseMessage = imageWithEmbed?.Resource?.Message;

                    if (response.Stream != null)
                    {
                        await response.Stream.DisposeAsync();
                    }

                    break;
                case ResponseType.Paginator:
                    var paginator = await interactiveService.SendPaginatorAsync(
                        new SingleCallbackComponentPaginator(response.ComponentPaginator),
                        context.Interaction,
                        TimeSpan.FromMinutes(DiscordConstants.PaginationTimeoutInSeconds),
                        ephemeral: ephemeral);
                    interactionResponseId = paginator.Message.Id;
                    break;
                case ResponseType.SupporterRequired:
                    await context.Interaction.SendResponseAsync(InteractionCallback.Message(
                        new InteractionMessageProperties()
                            .WithContent(
                                "This feature requires .fmbot supporter status. Use `/getsupporter` for more information.")
                            .WithFlags(MessageFlags.Ephemeral)));
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (response.ReferencedMusic != null)
            {
                PublicProperties.UsedCommandsReferencedMusic.TryAdd(context.Interaction.Id, response.ReferencedMusic);
            }

            if (response.EmoteReactions != null && response.EmoteReactions.Length != 0 &&
                response.EmoteReactions.FirstOrDefault()?.Length > 0 &&
                response.CommandResponse == CommandResponse.Ok &&
                context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall))
            {
                try
                {
                    var message = responseMessage ?? await context.Interaction.GetResponseAsync();
                    await GuildService.AddReactionsAsync(message, response.EmoteReactions);
                }
                catch (Exception e)
                {
                    await context.HandleCommandException(e, userService, "Could not add emote reactions", sendReply: false);
                    _ = (await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                            .WithContent("Could not add automatic emoji reactions.\n" +
                                         "-# Make sure the emojis still exist, the bot is the same server as where the emojis come from and the bot has permission to `Add Reactions`.")))
                        .DeleteAfterAsync(30);
                }
            }

            if (userService != null)
            {
                var interactionId = context.Interaction.Id;
                var commandResponse = response.CommandResponse;
                var artist = response.ReferencedMusic?.Artist;
                var album = response.ReferencedMusic?.Album;
                var track = response.ReferencedMusic?.Track;
                var hintShown = response.HintShown;

                if (!interactionResponseId.HasValue)
                {
                    var ogResponse = await context.Interaction.GetResponseAsync();
                    interactionResponseId = ogResponse?.Id;
                }
                if (interactionResponseId.HasValue)
                {
                    PublicProperties.UsedCommandsResponseMessageId.TryAdd(context.Interaction.Id, interactionResponseId.Value);
                    PublicProperties.UsedCommandsResponseContextId.TryAdd(interactionResponseId.Value, context.Interaction.Id);
                }

                await userService.UpdateCommandInteractionAsync(
                    interactionId,
                    commandResponse: commandResponse,
                    artist: artist,
                    album: album,
                    track: track,
                    hintShown: hintShown,
                    responseId: interactionResponseId);
            }
        }

        public async Task<ulong?> SendFollowUpResponse(InteractiveService interactiveService, ResponseModel response, UserService userService,
            bool ephemeral = false)
        {
            response.PrepareErrorGraph();
            await context.EnsureDeferCompleted();

            ulong? responseId = null;
            var flags = ephemeral ? MessageFlags.Ephemeral : (MessageFlags?)null;

            switch (response.ResponseType)
            {
                case ResponseType.Text:
                    var text = await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                        .WithContent(response.Text)
                        .WithAllowedMentions(AllowedMentionsProperties.None)
                        .WithFlags(flags)
                        .WithComponents(response.GetMessageComponents()));
                    responseId = text.Id;
                    break;
                case ResponseType.Embed:
                    var embedMessage = new InteractionMessageProperties()
                        .WithEmbeds([response.Embed])
                        .WithFlags(flags)
                        .WithComponents(response.GetMessageComponents());
                    if (response.Stream != null)
                    {
                        embedMessage.AddAttachments(new AttachmentProperties(response.FileName, response.Stream));
                    }

                    var embed = await context.Interaction.SendFollowupMessageAsync(embedMessage);
                    responseId = embed.Id;

                    if (response.Stream != null)
                    {
                        await response.Stream.DisposeAsync();
                    }

                    break;
                case ResponseType.ComponentsV2:
                    var followUpComponentsV2Flags = ephemeral
                        ? MessageFlags.IsComponentsV2 | MessageFlags.Ephemeral
                        : MessageFlags.IsComponentsV2;
                    if (response.Stream is { Length: > 0 })
                    {
                        response.FileName = StringExtensions.ReplaceInvalidChars(response.FileName);
                        var componentImage = await context.Interaction.SendFollowupMessageAsync(
                            new InteractionMessageProperties()
                                .AddAttachments(new AttachmentProperties(
                                    response.FileName,
                                    response.Stream).WithDescription(response.FileDescription))
                                .WithComponents(response.GetComponentsV2())
                                .WithFlags(followUpComponentsV2Flags)
                                .WithAllowedMentions(AllowedMentionsProperties.None));

                        await response.Stream.DisposeAsync();
                        responseId = componentImage.Id;
                    }
                    else
                    {
                        var components = await context.Interaction.SendFollowupMessageAsync(
                            new InteractionMessageProperties()
                                .WithComponents(response.GetComponentsV2())
                                .WithFlags(followUpComponentsV2Flags)
                                .WithAllowedMentions(AllowedMentionsProperties.None));
                        responseId = components.Id;
                    }

                    break;
                case ResponseType.Paginator:
                    var paginator = await interactiveService.SendPaginatorAsync(
                        response.ComponentPaginator.Build(),
                        context.Interaction,
                        TimeSpan.FromMinutes(DiscordConstants.PaginationTimeoutInSeconds),
                        InteractionCallbackType.DeferredMessage,
                        ephemeral: ephemeral);
                    responseId = paginator.Message?.Id;
                    break;
                case ResponseType.ImageWithEmbed:
                    response.FileName =
                        StringExtensions.ReplaceInvalidChars(response.FileName);
                    var imageWithEmbed = await context.Interaction.SendFollowupMessageAsync(
                        new InteractionMessageProperties()
                            .AddAttachments(new AttachmentProperties(
                                response.Spoiler ? $"SPOILER_{response.FileName}" : response.FileName,
                                response.Stream).WithDescription(response.FileDescription))
                            .WithEmbeds([response.Embed])
                            .WithFlags(flags)
                            .WithComponents(response.GetMessageComponents()));

                    await response.Stream.DisposeAsync();
                    responseId = imageWithEmbed.Id;
                    break;
                case ResponseType.ImageOnly:
                    response.FileName =
                        StringExtensions.ReplaceInvalidChars(response.FileName);
                    var image = await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                        .AddAttachments(new AttachmentProperties(
                            response.Spoiler ? $"SPOILER_{response.FileName}" : response.FileName,
                            response.Stream).WithDescription(response.FileDescription))
                        .WithFlags(flags));

                    await response.Stream.DisposeAsync();
                    responseId = image.Id;
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (responseId.HasValue)
            {
                PublicProperties.UsedCommandsResponseMessageId.TryAdd(context.Interaction.Id, responseId.Value);
                PublicProperties.UsedCommandsResponseContextId.TryAdd(responseId.Value, context.Interaction.Id);
            }

            if (response.ReferencedMusic != null)
            {
                PublicProperties.UsedCommandsReferencedMusic.TryAdd(context.Interaction.Id, response.ReferencedMusic);
            }

            if (response.EmoteReactions != null && response.EmoteReactions.Length != 0 &&
                response.EmoteReactions.FirstOrDefault()?.Length > 0 &&
                response.CommandResponse == CommandResponse.Ok &&
                context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall))
            {
                try
                {
                    var message = await context.Interaction.GetResponseAsync();
                    await GuildService.AddReactionsAsync(message, response.EmoteReactions);
                }
                catch (Exception e)
                {
                    await context.HandleCommandException(e, userService, "Could not add emote reactions", sendReply: false);
                    _ = (await context.Interaction.SendFollowupMessageAsync(new InteractionMessageProperties()
                            .WithContent("Could not add automatic emoji reactions.\n" +
                                         "-# Make sure the emojis still exist, the bot is the same server as where the emojis come from and the bot has permission to `Add Reactions`.")))
                        .DeleteAfterAsync(30);
                }
            }

            if (userService != null && responseId.HasValue)
            {
                var interactionId = context.Interaction.Id;
                var responseIdForDb = responseId.Value;
                var commandResponse = response.CommandResponse;
                var artist = response.ReferencedMusic?.Artist;
                var album = response.ReferencedMusic?.Album;
                var track = response.ReferencedMusic?.Track;
                var hintShown = response.HintShown;

                await userService.UpdateCommandInteractionAsync(
                    interactionId,
                    responseId: responseIdForDb,
                    commandResponse: commandResponse,
                    artist: artist,
                    album: album,
                    track: track,
                    hintShown: hintShown);
            }

            return responseId;
        }
    }

    public static async Task UpdateInteractionEmbed(this ComponentInteractionContext context, ResponseModel response,
        InteractiveService interactiveService = null, bool defer = true)
    {
        var message = (context.Interaction as MessageComponentInteraction)?.Message
                      ?? (context.Interaction as ModalInteraction)?.Message;

        if (message == null)
        {
            return;
        }

        if (response.ResponseType == ResponseType.Paginator)
        {
            var hadPendingDefer = await context.EnsureDeferCompleted();
            if (defer && !hadPendingDefer)
            {
                await context.Interaction.SendResponseAsync(InteractionCallback.DeferredModifyMessage);
            }

            await context.ModifyPaginator(interactiveService, message, response);
            return;
        }

        await context.ModifyMessage(message, response, defer, interactiveService: interactiveService);
    }




    extension(InteractiveService interactiveService)
    {
        public void CancelPaginator(ulong messageId)
        {
            if (interactiveService.TryRemoveCallback(messageId, out var callback))
            {
                callback.Cancel();
            }
        }
    }

    extension(IInteractionContext context)
    {
        public async Task DisableButtonsAndMenus(string specificButtonOnly = null)
        {
            var message = (context.Interaction as MessageComponentInteraction)?.Message
                          ?? (context.Interaction as ModalInteraction)?.Message;
            if (message == null)
                return;

            var newComponents = message.Components.WithDisabled(specificButtonOnly);

            await context.EnsureDeferCompleted();
            await context.Interaction.ModifyResponseAsync(m => m.Components = newComponents);
        }

        public async Task DisableInteractionButtons(bool interactionEdit = false,
            string specificButtonOnly = null, bool addLoaderToSpecificButton = false)
        {
            var message = (context.Interaction as MessageComponentInteraction)?.Message;

            if (message == null)
            {
                return;
            }

            var newComponents = new ActionRowProperties();
            foreach (var component in message.Components)
            {
                if (component is not ActionRow actionRow)
                {
                    continue;
                }

                foreach (var subComponent in actionRow.Components)
                {
                    if (subComponent is Button button)
                    {
                        if (specificButtonOnly != null && specificButtonOnly == button.CustomId)
                        {
                            if (addLoaderToSpecificButton)
                            {
                                newComponents.AddComponents(
                                    new ButtonProperties(button.CustomId, button.Label, button.Style)
                                    {
                                        Emoji = EmojiProperties.Custom(DiscordConstants.Loading),
                                        Disabled = true
                                    });
                            }
                            else
                            {
                                newComponents.AddComponents(
                                    new ButtonProperties(button.CustomId, button.Label, button.Style)
                                    {
                                        Emoji = ToEmojiProperties(button.Emoji),
                                        Disabled = true
                                    });
                            }
                        }
                        else if (specificButtonOnly == null)
                        {
                            newComponents.AddComponents(
                                new ButtonProperties(button.CustomId, button.Label, button.Style)
                                {
                                    Emoji = ToEmojiProperties(button.Emoji),
                                    Disabled = true
                                });
                        }
                        else
                        {
                            newComponents.AddComponents(
                                new ButtonProperties(button.CustomId, button.Label, button.Style)
                                {
                                    Emoji = ToEmojiProperties(button.Emoji),
                                    Disabled = false
                                });
                        }
                    }
                }
            }

            await context.ModifyComponents(message, newComponents, interactionEdit);
        }

        public async Task AddLinkButton(LinkButtonProperties extraButton)
        {
            var message = (context.Interaction as MessageComponentInteraction)?.Message;

            if (message == null)
            {
                return;
            }

            var newComponents = new ActionRowProperties();
            foreach (var component in message.Components)
            {
                if (component is not ActionRow actionRow)
                {
                    continue;
                }

                foreach (var subComponent in actionRow.Components)
                {
                    if (subComponent is Button button)
                    {
                        newComponents.AddComponents(new ButtonProperties(button.CustomId, button.Label, button.Style)
                        {
                            Emoji = ToEmojiProperties(button.Emoji),
                            Disabled = true
                        });
                    }
                }
            }

            newComponents.AddComponents(extraButton);

            await context.ModifyComponents(message, newComponents);
        }

        public async Task EnableInteractionButtons()
        {
            var message = (context.Interaction as MessageComponentInteraction)?.Message;

            if (message == null)
            {
                return;
            }

            var newComponents = new ActionRowProperties();
            foreach (var component in message.Components)
            {
                if (component is not ActionRow actionRow)
                {
                    continue;
                }

                foreach (var subComponent in actionRow.Components)
                {
                    if (subComponent is Button button)
                    {
                        newComponents.AddComponents(new ButtonProperties(button.CustomId, button.Label, button.Style)
                        {
                            Emoji = ToEmojiProperties(button.Emoji),
                            Disabled = false
                        });
                    }
                }
            }

            await context.ModifyComponents(message, newComponents);
        }

        public async Task UpdateMessageEmbed(ResponseModel response,
            string messageId, bool interactionEdit = false, bool defer = true)
        {
            RestMessage msg = null;
            if (!context.RespondsThroughInteraction(interactionEdit))
            {
                msg = await context.Interaction.Channel.GetMessageAsync(ulong.Parse(messageId));
            }

            await context.ModifyMessage(msg, response, defer, interactionEdit);
        }

        private bool RespondsThroughInteraction(bool interactionEdit)
        {
            if (interactionEdit || context.Interaction is MessageComponentInteraction or ModalInteraction)
            {
                return true;
            }

            return context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType
                       .UserInstall) &&
                   !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType
                       .GuildInstall);
        }

        public async Task ModifyComponents(RestMessage message,
            ActionRowProperties newComponents, bool interactionEdit = false)
        {
            await context.EnsureDeferCompleted();

            var components = newComponents != null ? new[] { newComponents } : null;
            var isUserInstalledApp =
                context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall);
            var isComponentInteraction = context.Interaction is MessageComponentInteraction or ModalInteraction;

            if (isUserInstalledApp || interactionEdit || isComponentInteraction)
            {
                await context.Interaction.ModifyResponseAsync(m => m.Components = components);
            }
            else
            {
                await message.ModifyAsync(m => m.Components = components);
            }
        }

        public async Task ModifyComponentsList(RestMessage message,
            IEnumerable<IMessageComponentProperties> newComponents, bool interactionEdit = false)
        {
            await context.EnsureDeferCompleted();

            var isUserInstalledApp =
                context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall);
            var isComponentInteraction = context.Interaction is MessageComponentInteraction or ModalInteraction;

            if (isUserInstalledApp || interactionEdit || isComponentInteraction)
            {
                await context.Interaction.ModifyResponseAsync(m => m.Components = newComponents);
            }
            else
            {
                await message.ModifyAsync(m => m.Components = newComponents);
            }
        }

        public async Task ModifyMessage(RestMessage message,
            ResponseModel response, bool defer = true, bool interactionEdit = false,
            InteractiveService interactiveService = null)
        {
            response.PrepareErrorGraph();
            var hadPendingDefer = await context.EnsureDeferCompleted();
            if (defer && !hadPendingDefer)
            {
                await context.Interaction.SendResponseAsync(InteractionCallback.DeferredModifyMessage);
            }

            var editedMessageId = context.RespondsThroughInteraction(interactionEdit)
                ? (context.Interaction as MessageComponentInteraction)?.Message?.Id
                  ?? (context.Interaction as ModalInteraction)?.Message?.Id
                : message?.Id;
            if (editedMessageId.HasValue)
            {
                interactiveService?.CancelPaginator(editedMessageId.Value);
            }

            IEnumerable<IMessageComponentProperties> components = response.ResponseType == ResponseType.ComponentsV2
                ? response.GetComponentsV2() ?? []
                : response.GetMessageComponents() ?? [];

            var spoilerPrefix = response.Spoiler && response.ResponseType != ResponseType.ComponentsV2;
            var attachments = response.Stream != null
                ? new List<AttachmentProperties>
                {
                    new(spoilerPrefix ? $"SPOILER_{response.FileName}" : response.FileName, response.Stream)
                }
                : [];

            if (context.RespondsThroughInteraction(interactionEdit))
            {
                await context.Interaction.ModifyResponseAsync(m =>
                {
                    m.Components = components;
                    m.Embeds = response.ResponseType == ResponseType.ComponentsV2 ? [] : [response.Embed];
                    m.Attachments = attachments;
                    m.AllowedMentions = AllowedMentionsProperties.None;
                    if (response.ResponseType == ResponseType.ComponentsV2)
                    {
                        m.Flags = MessageFlags.IsComponentsV2;
                    }
                });
            }
            else
            {
                await message.ModifyAsync(m =>
                {
                    m.Components = components;
                    m.Embeds = response.ResponseType == ResponseType.ComponentsV2 ? [] : [response.Embed];
                    m.Attachments = attachments;
                    m.AllowedMentions = AllowedMentionsProperties.None;
                    if (response.ResponseType == ResponseType.ComponentsV2)
                    {
                        m.Flags = MessageFlags.IsComponentsV2;
                    }
                });
            }
        }

        private async Task ModifyPaginator(InteractiveService interactiveService,
            Message message, ResponseModel response)
        {
            interactiveService.CancelPaginator(message.Id);

            var userInstallOnly = context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.UserInstall) &&
                                  !context.Interaction.AuthorizingIntegrationOwners.ContainsKey(ApplicationIntegrationType.GuildInstall);

            if (userInstallOnly || message.Flags.HasFlag(MessageFlags.Ephemeral))
            {
                _ = interactiveService.SendPaginatorAsync(
                    response.ComponentPaginator.Build(),
                    context.Interaction,
                    TimeSpan.FromMinutes(DiscordConstants.PaginationTimeoutInSeconds),
                    InteractionCallbackType.DeferredModifyMessage);
            }
            else
            {
                if (message.Attachments != null && message.Attachments.Any())
                {
                    await message.ModifyAsync(m => { m.Attachments = null; });
                }

                _ = interactiveService.SendPaginatorAsync(
                    response.ComponentPaginator.Build(),
                    message,
                    TimeSpan.FromMinutes(DiscordConstants.PaginationTimeoutInSeconds));
            }
        }
    }
}

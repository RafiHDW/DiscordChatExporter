using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exceptions;
using DiscordChatExporter.Core.Exporting.Partitioning;
using Gress;

namespace DiscordChatExporter.Core.Exporting;

public class ChannelExporter(DiscordClient discord)
{
    public async ValueTask ExportChannelAsync(
        ExportRequest request,
        IProgress<Percentage>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        // Forum channels don't have messages, they are just a list of threads
        if (request.Channel.Kind == ChannelKind.GuildForum)
        {
            throw new DiscordChatExporterException(
                $"Channel '{request.Channel.Name}' "
                    + $"of guild '{request.Guild.Name}' "
                    + $"is a forum and cannot be exported directly. "
                    + "You need to pull its threads and export them individually."
            );
        }

        ExistingJsonExport? existingExport = null;
        if (request.ShouldUpdateExisting)
        {
            ValidateUpdateRequest(request);

            if (File.Exists(request.OutputFilePath))
            {
                existingExport = JsonExportTailReader.Read(
                    request.OutputFilePath,
                    request.Channel.Id
                );
            }
        }

        var effectiveAfter = request.After;
        if (existingExport?.LastMessageId is { } lastMessageId)
        {
            effectiveAfter =
                effectiveAfter is { } requestedAfter && requestedAfter > lastMessageId
                    ? requestedAfter
                    : lastMessageId;
        }

        // Build context
        var context = new ExportContext(discord, request);
        await context.PopulateChannelsAndRolesAsync(cancellationToken);

        // Initialize the exporter before further checks to ensure the file is created even if
        // an exception is thrown after this point (skipped when updating an existing file).
        await using var messageExporter = new MessageExporter(context, existingExport);

        // Check if the channel is empty
        if (request.Channel.IsEmpty)
        {
            if (existingExport is not null)
                return;

            throw new ChannelEmptyException(
                $"Channel '{request.Channel.Name}' "
                    + $"of guild '{request.Guild.Name}' "
                    + $"does not contain any messages; an empty file will be created."
            );
        }

        // Check if the 'before' and 'after' boundaries are valid
        if (
            (
                request.Before is not null
                && !request.Channel.MayHaveMessagesBefore(request.Before.Value)
            )
            || (
                effectiveAfter is not null
                && !request.Channel.MayHaveMessagesAfter(effectiveAfter.Value)
            )
            || (
                effectiveAfter is not null
                && request.Before is not null
                && effectiveAfter.Value.Value >= request.Before.Value.Value
            )
        )
        {
            if (existingExport is not null)
                return;

            throw new ChannelEmptyException(
                $"Channel '{request.Channel.Name}' "
                    + $"of guild '{request.Guild.Name}' "
                    + $"does not contain any messages within the specified period; an empty file will be created."
            );
        }

        var messages = !request.IsReverseMessageOrder
            ? discord.GetMessagesAsync(
                request.Channel.Id,
                effectiveAfter,
                request.Before,
                progress,
                cancellationToken
            )
            : discord.GetMessagesInReverseAsync(
                request.Channel.Id,
                effectiveAfter,
                request.Before,
                progress,
                cancellationToken
            );

        await foreach (var message in messages)
        {
            try
            {
                if (
                    existingExport?.LastMessageId is { } existingLastMessageId
                    && message.Id.Value <= existingLastMessageId.Value
                )
                {
                    continue;
                }

                // Resolve members for referenced users
                foreach (var user in message.GetReferencedUsers())
                    await context.PopulateMemberAsync(user, cancellationToken);

                // Export the message
                if (request.MessageFilter.IsMatch(message))
                    await messageExporter.ExportMessageAsync(message, cancellationToken);
            }
            catch (Exception ex)
            {
                // Provide more context to the exception, to simplify debugging based on error messages
                throw new DiscordChatExporterException(
                    $"Failed to export message #{message.Id} "
                        + $"in channel '{request.Channel.Name}' (#{request.Channel.Id}) "
                        + $"of guild '{request.Guild.Name} (#{request.Guild.Id})'.",
                    ex is not DiscordChatExporterException dex || dex.IsFatal,
                    ex
                );
            }
        }
    }

    private static void ValidateUpdateRequest(ExportRequest request)
    {
        if (request.Format != ExportFormat.Json)
        {
            throw new DiscordChatExporterException(
                "Updating an existing export is only supported for the JSON format."
            );
        }

        if (request.PartitionLimit is not NullPartitionLimit)
        {
            throw new DiscordChatExporterException(
                "Updating an existing export cannot be used with partitioning."
            );
        }

        if (request.IsReverseMessageOrder)
        {
            throw new DiscordChatExporterException(
                "Updating an existing export cannot be used with reverse message order."
            );
        }
    }
}

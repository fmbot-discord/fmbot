using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using CsvHelper;
using CsvHelper.Configuration;
using FMBot.Bot.Extensions;
using FMBot.Bot.Models;
using FMBot.Domain.Enums;
using FMBot.Domain.Models;
using FMBot.Persistence.Domain.Models;
using FMBot.Persistence.Repositories;
using User = FMBot.Persistence.Domain.Models.User;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NetCord;
using Npgsql;
using Serilog;
using Web.InternalApi;
using Timestamp = Google.Protobuf.WellKnownTypes.Timestamp;

namespace FMBot.Bot.Services;

public class ImportService(
    HttpClient httpClient,
    IOptions<BotSettings> botSettings,
    TimeEnrichment.TimeEnrichmentClient timeEnrichment,
    ArtistEnrichment.ArtistEnrichmentClient artistEnrichment,
    IMemoryCache cache,
    IdResolutionService idResolutionService)
{
    private readonly BotSettings _botSettings = botSettings.Value;

    private const long MaxImportBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxImportRecords = 3_000_000;

    public async Task<(ImportStatus status, List<AppleMusicCsvImportModel> result)> HandleAppleMusicFiles(User user,
        Attachment attachment)
    {
        var appleMusicPlays = new List<AppleMusicCsvImportModel>();

        var csvConfig = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            BadDataFound = null,
        };

        Log.Information(
            "Importing: {userId} / {discordUserId} - HandleAppleMusicFiles - Processing {fileName}",
            user.UserId, user.DiscordUserId, attachment.FileName);
        if (attachment.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await httpClient.GetStreamAsync(attachment.Url);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

            if (!zip.Entries.Any(a =>
                    a.FullName.EndsWith("Apple Music Play Activity.csv", StringComparison.OrdinalIgnoreCase)))
            {
                var innerZipEntry = zip.Entries.FirstOrDefault(f =>
                    f.FullName.EndsWith("Apple_Media_Services.zip", StringComparison.OrdinalIgnoreCase));
                if (innerZipEntry == null)
                {
                    Log.Information(
                        "Importing: {userId} / {discordUserId} - HandleAppleMusicFiles - Could not find 'Apple_Media_Services.zip' inside first zip - {zipName}",
                        user.UserId, user.DiscordUserId, attachment.FileName);

                    return (ImportStatus.UnknownFailure, null);
                }

                if (innerZipEntry.Length > MaxImportBytes)
                {
                    Log.Warning(
                        "Importing: {userId} / {discordUserId} - HandleAppleMusicFiles - 'Apple_Media_Services.zip' is too large ({size} bytes) - {zipName}",
                        user.UserId, user.DiscordUserId, innerZipEntry.Length, attachment.FileName);

                    return (ImportStatus.UnknownFailure, null);
                }

                await using var innerZipStream = innerZipEntry.Open();
                using var innerZip = new ZipArchive(innerZipStream, ZipArchiveMode.Read);

                var csvEntry = innerZip.Entries.FirstOrDefault(f =>
                    f.FullName.EndsWith("Apple Music Play Activity.csv", StringComparison.OrdinalIgnoreCase));
                if (csvEntry != null)
                {
                    await ExtractPlaysFromCsv(csvEntry);
                }
            }
            else
            {
                var csvEntry = zip.Entries.FirstOrDefault(f =>
                    f.FullName.EndsWith("Apple Music Play Activity.csv", StringComparison.OrdinalIgnoreCase));
                if (csvEntry != null)
                {
                    await ExtractPlaysFromCsv(csvEntry);
                }
            }
        }

        if (attachment.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await httpClient.GetStreamAsync(attachment.Url);
            using var innerCsvStreamReader = new StreamReader(stream);

            try
            {
                using var csv = new CsvReader(innerCsvStreamReader, csvConfig);

                appleMusicPlays.AddRange(GetValidAppleMusicRecords(csv));
            }
            catch (Exception e)
            {
                Log.Information(
                    "Importing: {userId} / {discordUserId} - HandleAppleMusicFiles - Failed to parse csv - {zipName}",
                    user.UserId, user.DiscordUserId, attachment.FileName);
                return (ImportStatus.WrongCsvFailure, appleMusicPlays);
            }
        }

        if (appleMusicPlays.Count > MaxImportRecords)
        {
            Log.Warning(
                "Importing: {userId} / {discordUserId} - HandleAppleMusicFiles - Too many plays (over {maxRecords}) - {fileName}",
                user.UserId, user.DiscordUserId, MaxImportRecords, attachment.FileName);

            return (ImportStatus.UnknownFailure, null);
        }

        if (appleMusicPlays.Any())
        {
            return (ImportStatus.Success, appleMusicPlays);
        }

        return (ImportStatus.UnknownFailure, null);

        async Task ExtractPlaysFromCsv(ZipArchiveEntry csvEntry)
        {
            if (csvEntry.Length > MaxImportBytes)
            {
                Log.Warning(
                    "Importing: {userId} / {discordUserId} - HandleAppleMusicFiles - 'Apple Music Play Activity.csv' is too large ({size} bytes) - {zipName}",
                    user.UserId, user.DiscordUserId, csvEntry.Length, attachment.FileName);
                return;
            }

            await using var innerCsvStream = csvEntry.Open();
            using var innerCsvStreamReader = new StreamReader(innerCsvStream);

            var csv = new CsvReader(innerCsvStreamReader, csvConfig);

            appleMusicPlays.AddRange(GetValidAppleMusicRecords(csv));
        }
    }

    private static List<AppleMusicCsvImportModel> GetValidAppleMusicRecords(CsvReader csv)
    {
        return csv.GetRecords<AppleMusicCsvImportModel>()
            .Where(w => w.PlayDurationMs > 0 &&
                        !string.IsNullOrWhiteSpace(w.AlbumName) &&
                        !string.IsNullOrWhiteSpace(w.SongName))
            .Take(MaxImportRecords + 1)
            .ToList();
    }

    public async Task<(RepeatedField<PlayWithoutArtist> userPlays, string matchFoundPercentage)>
        AppleMusicImportAddArtists(User user, List<AppleMusicCsvImportModel> appleMusicPlays)
    {
        var simplePlays = appleMusicPlays
            .Where(w => w.AlbumName != null &&
                        w.SongName != null &&
                        w.PlayDurationMs.HasValue &&
                        w.MediaDurationMs.HasValue &&
                        w.EventStartTimestamp.HasValue)
            .Select(s => new PlayWithoutArtist
            {
                ArtistName = s.ArtistName,
                AlbumName = s.AlbumName
                    .Replace("- EP", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("- Single", "", StringComparison.OrdinalIgnoreCase)
                    .TrimEnd(),
                TrackName = s.SongName,
                MsPlayed = s.PlayDurationMs.Value,
                MediaLength = s.MediaDurationMs.Value,
                Ts = DateTime.SpecifyKind(s.EventStartTimestamp.Value, DateTimeKind.Utc).ToTimestamp()
            });

        var repeatedField = new RepeatedField<PlayWithoutArtist>();
        repeatedField.AddRange(simplePlays);

        var appleMusicImports = new PlayWithoutArtistRequest
        {
            Plays = { repeatedField }
        };

        var playsWithArtist = await artistEnrichment.AddArtistToPlaysAsync(appleMusicImports);

        Log.Information(
            "Importing: {userId} / {discordUserId} - AppleMusicImportToUserPlays - Total {totalPlays} - Artist found {artistFound} - Artist not found {artistNotFound}",
            user.UserId, user.DiscordUserId, playsWithArtist.Plays.Count, playsWithArtist.ArtistFound,
            playsWithArtist.ArtistNotFound);

        var validPlays = playsWithArtist.Plays
            .Where(w => IsValidScrobble(w.MsPlayed, w.MediaLength)).ToList();

        Log.Information(
            "Importing: {userId} / {discordUserId} - AppleMusicImportToUserPlays - {validScrobbles} plays left after listening time filter",
            user.UserId, user.DiscordUserId, validPlays.Count);

        var matchFoundPercentage = playsWithArtist.Plays.Count == 0
            ? "0%"
            : $"{(decimal)playsWithArtist.ArtistFound / playsWithArtist.Plays.Count:0%}";

        return (playsWithArtist.Plays, matchFoundPercentage);
    }

    public static List<UserPlay> AppleMusicImportsToValidUserPlays(User user,
        RepeatedField<PlayWithoutArtist> appleMusicPlays)
    {
        var validPlays = appleMusicPlays
            .Where(w => IsValidScrobble(w.MsPlayed, w.MediaLength)).ToList();

        Log.Information(
            "Importing: {userId} / {discordUserId} - AppleMusicImportToUserPlays - {validScrobbles} plays left after listening time filter",
            user.UserId, user.DiscordUserId, validPlays.Count);

        return validPlays.Select(s => new UserPlay
        {
            UserId = user.UserId,
            TimePlayed = DateTime.SpecifyKind(s.Ts.ToDateTime(), DateTimeKind.Utc),
            ArtistName = !string.IsNullOrWhiteSpace(s.ArtistName) ? s.ArtistName : null,
            AlbumName = !string.IsNullOrWhiteSpace(s.AlbumName) ? s.AlbumName : null,
            TrackName = !string.IsNullOrWhiteSpace(s.TrackName) ? s.TrackName : null,
            MsPlayed = s.MsPlayed,
            PlaySource = PlaySource.AppleMusicImport
        }).ToList();
    }

    private static bool IsValidScrobble(long msPlayed, long mediaLength)
    {
        return msPlayed switch
        {
            < 30000 => false,
            > 240000 => true,
            _ => msPlayed > mediaLength / 2
        };
    }

    public async Task<(ImportStatus status, List<SpotifyEndSongImportModel> result, List<string> processedFiles)>
        HandleSpotifyFiles(User user, IEnumerable<Attachment> attachments)
    {
        try
        {
            var spotifyPlays = new List<SpotifyEndSongImportModel>();
            var processedFiles = new List<string>();
            var failedFiles = new List<string>();
            var wrongPackage = false;
            long importBytes = 0;

            foreach (var attachment in attachments.Where(w => w?.Url != null && w.FileName.Contains(".json", StringComparison.OrdinalIgnoreCase))
                         .GroupBy(g => g.FileName))
            {
                importBytes += attachment.First().Size;
                if (importBytes > MaxImportBytes)
                {
                    return SpotifyImportTooLarge(user, importBytes, spotifyPlays.Count);
                }

                await using var stream = await httpClient.GetStreamAsync(attachment.First().Url);

                try
                {
                    var result = await JsonSerializer.DeserializeAsyncEnumerable<SpotifyEndSongImportModel>(stream)
                        .Take(MaxImportRecords - spotifyPlays.Count + 1)
                        .ToListAsync();

                    spotifyPlays.AddRange(result);
                    if (spotifyPlays.Count > MaxImportRecords)
                    {
                        return SpotifyImportTooLarge(user, importBytes, spotifyPlays.Count);
                    }

                    processedFiles.Add(attachment.Key);
                }
                catch (JsonException)
                {
                    failedFiles.Add(attachment.Key);
                }
                catch (Exception e)
                {
                    Log.Error(e, "Importing: {userId} / {discordUserId} - Error in import .zip file ({fileName})",
                        user.UserId, user.DiscordUserId, attachment.Key);
                }
            }

            foreach (var attachment in attachments.Where(w => w?.Url != null && w.FileName.Contains(".zip", StringComparison.OrdinalIgnoreCase))
                         .GroupBy(g => g.FileName))
            {
                await using var stream = await httpClient.GetStreamAsync(attachment.First().Url);

                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

                if (zip.Entries.Any(w => w.Name.Contains("Userdata", StringComparison.OrdinalIgnoreCase)))
                {
                    return (ImportStatus.WrongPackageFailure, null, null);
                }

                if (zip.Entries.Any(w => w.Name.Equals("Identity.json", StringComparison.OrdinalIgnoreCase)))
                {
                    wrongPackage = true;
                }

                foreach (var entry in zip.Entries.Where(w => w.Name.Contains(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    importBytes += entry.Length;
                    if (importBytes > MaxImportBytes)
                    {
                        return SpotifyImportTooLarge(user, importBytes, spotifyPlays.Count);
                    }

                    try
                    {
                        await using var zipStream = await entry.OpenAsync();
                        var result = await JsonSerializer.DeserializeAsyncEnumerable<SpotifyEndSongImportModel>(zipStream)
                            .Take(MaxImportRecords - spotifyPlays.Count + 1)
                            .ToListAsync();

                        spotifyPlays.AddRange(result);
                        if (spotifyPlays.Count > MaxImportRecords)
                        {
                            return SpotifyImportTooLarge(user, importBytes, spotifyPlays.Count);
                        }

                        processedFiles.Add(entry.Name);
                    }
                    catch (JsonException)
                    {
                        failedFiles.Add(entry.Name);
                    }
                    catch (Exception e)
                    {
                        Log.Error(e, "Importing: {userId} / {discordUserId} - Error in import .zip file ({fileName})",
                            user.UserId, user.DiscordUserId, entry.Name);
                    }
                }
            }

            if (failedFiles.Count > 0)
            {
                Log.Warning(
                    "Importing: {userId} / {discordUserId} - HandleSpotifyFiles - {failedFileCount} files could not be read as streaming history ({failedFiles})",
                    user.UserId, user.DiscordUserId, failedFiles.Count, failedFiles);
            }

            if (wrongPackage && spotifyPlays.All(a => a.MsPlayed == 0))
            {
                return (ImportStatus.WrongPackageFailure, null, null);
            }

            return (ImportStatus.Success, spotifyPlays, processedFiles);
        }
        catch (Exception e)
        {
            Log.Error(e, "Importing: {userId} / {discordUserId} - Error while attempting to process Spotify import file",
                user.UserId, user.DiscordUserId);
            return (ImportStatus.UnknownFailure, null, null);
        }
    }

    private static (ImportStatus status, List<SpotifyEndSongImportModel> result, List<string> processedFiles)
        SpotifyImportTooLarge(User user, long importBytes, int importRecords)
    {
        Log.Warning(
            "Importing: {userId} / {discordUserId} - HandleSpotifyFiles - Import too large ({importBytes} bytes, {importRecords} records)",
            user.UserId, user.DiscordUserId, importBytes, importRecords);

        return (ImportStatus.UnknownFailure, null, null);
    }

    public async Task<List<UserPlay>> SpotifyImportToUserPlays(User user, List<SpotifyEndSongImportModel> spotifyPlays)
    {
        var simplePlays = spotifyPlays
            .Where(w => w.MasterMetadataAlbumArtistName != null &&
                        w.MasterMetadataTrackName != null)
            .Select(s => new SpotifyImportModel
            {
                MsPlayed = s.MsPlayed,
                MasterMetadataAlbumAlbumName = s.MasterMetadataAlbumAlbumName ?? "",
                MasterMetadataAlbumArtistName = s.MasterMetadataAlbumArtistName,
                MasterMetadataTrackName = s.MasterMetadataTrackName,
                Ts = Timestamp.FromDateTime(s.Ts.ToUniversalTime())
            });

        var repeatedField = new RepeatedField<SpotifyImportModel>();
        repeatedField.AddRange(simplePlays);

        var spotifyImports = new SpotifyImportsRequest
        {
            ImportedEndSongs = { repeatedField }
        };

        var filterInvalidPlays = await timeEnrichment.FilterInvalidSpotifyImportsAsync(spotifyImports);

        Log.Information(
            "Importing: {userId} / {discordUserId} - SpotifyImportToUserPlays found {validPlays} valid plays and {invalidPlays} invalid plays",
            user.UserId, user.DiscordUserId, filterInvalidPlays.ValidImports.Count, filterInvalidPlays.InvalidPlays);

        return filterInvalidPlays.ValidImports.Select(s => new UserPlay
        {
            UserId = user.UserId,
            TimePlayed = DateTime.SpecifyKind(s.Ts.ToDateTime(), DateTimeKind.Utc),
            ArtistName = s.MasterMetadataAlbumArtistName,
            AlbumName = !string.IsNullOrWhiteSpace(s.MasterMetadataAlbumAlbumName)
                ? s.MasterMetadataAlbumAlbumName
                : null,
            TrackName = s.MasterMetadataTrackName,
            PlaySource = PlaySource.SpotifyImport,
            MsPlayed = s.MsPlayed
        }).ToList();
    }

    public async Task<List<UserPlay>> RemoveDuplicateImports(int userId, IEnumerable<UserPlay> userPlays)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        var existingPlays = await PlayRepository.GetAllUserPlays(userId, connection);

        var importTimesByTrack = existingPlays
            .Where(w => w.PlaySource == PlaySource.SpotifyImport || w.PlaySource == PlaySource.AppleMusicImport)
            .GroupBy(g => (g.ArtistName, g.TrackName))
            .ToDictionary(d => d.Key, d => d.Select(s => s.TimePlayed).ToList());

        var duplicateTolerance = TimeSpan.FromSeconds(10);

        var playsToReturn = new List<UserPlay>();
        foreach (var userPlay in userPlays)
        {
            var key = (userPlay.ArtistName, userPlay.TrackName);

            if (!importTimesByTrack.TryGetValue(key, out var existingTimes))
            {
                existingTimes = [];
                importTimesByTrack[key] = existingTimes;
            }

            if (existingTimes.Any(t => (t - userPlay.TimePlayed).Duration() <= duplicateTolerance))
            {
                continue;
            }

            playsToReturn.Add(userPlay);
            existingTimes.Add(userPlay.TimePlayed);
        }

        return playsToReturn;
    }

    public async Task UpdateExistingScrobbleSource(User user)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.SetDefaultSourceForPlays(user.UserId, connection);
        Log.Information("Importing: {userId} / {discordUserId} - Set default data source", user.UserId,
            user.DiscordUserId);
    }

    public async Task InsertImportPlays(User user, IList<UserPlay> plays)
    {
        if (plays != null && plays.Any())
        {
            var playList = plays as IReadOnlyList<UserPlay> ?? plays.ToList();
            await idResolutionService.ResolvePlayIds(playList);

            await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
            await connection.OpenAsync();

            var inserted = await PlayRepository.InsertTimeSeriesPlays(playList, connection);
            Log.Information(
                "Importing: {userId} / {discordUserId} - Inserted {insertCount} plays (Should be {importCount})",
                user.UserId, user.DiscordUserId, inserted, playList.Count);
        }
        else
        {
            Log.Error("Importing: {userId} / {discordUserId} Tried to insert 0 import plays!", user.UserId,
                user.DiscordUserId);
        }
    }

    public async Task RemoveImportedSpotifyPlays(User user)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.RemoveAllImportedSpotifyPlays(user.UserId, connection);

        Log.Information("Importing: {userId} / {discordUserId} - Removed imported Spotify plays", user.UserId,
            user.DiscordUserId);
    }

    public async Task RemoveImportedAppleMusicPlays(User user)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.RemoveAllImportedAppleMusicPlays(user.UserId, connection);

        Log.Information("Importing: {userId} / {discordUserId} - Removed imported Apple Music plays", user.UserId,
            user.DiscordUserId);
    }

    public async Task<bool> HasImported(int userId)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        return await PlayRepository.HasImported(userId, connection);
    }

    public static string AddImportDescription(StringBuilder stringBuilder, List<PlaySource> playSources)
    {
        if (playSources == null || playSources.Count == 0)
        {
            return null;
        }

        if (playSources.Contains(PlaySource.SpotifyImport) && playSources.Contains(PlaySource.AppleMusicImport))
        {
            stringBuilder.AppendLine("Contains imported Spotify and Apple Music plays");
        }
        else if (playSources.Contains(PlaySource.SpotifyImport))
        {
            stringBuilder.AppendLine("Contains imported Spotify plays");
        }
        else if (playSources.Contains(PlaySource.AppleMusicImport))
        {
            stringBuilder.AppendLine("Contains imported Apple Music plays");
        }

        return null;
    }

    public string StoreImportReference(ReferencedMusic importEdit)
    {
        var id = CommandContextExtensions.GenerateRandomCode();

        cache.Set($"impref-{id}", importEdit, TimeSpan.FromDays(2));

        return id;
    }

    public ReferencedMusic GetImportRef(string id)
    {
        return cache.Get<ReferencedMusic>($"impref-{id}");
    }

    public async Task RenameArtistImports(User user, string oldArtistName, string newArtistName)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.RenameArtistImports(user.UserId, connection, oldArtistName, newArtistName);

        Log.Information("Importing: {userId} / {discordUserId} - Renamed artist {oldArtistName} to {newArtistName}",
            user.UserId, user.DiscordUserId, oldArtistName, newArtistName);
    }

    public async Task DeleteArtistImports(User user, string artistName)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.DeleteArtistImports(user.UserId, connection, artistName);

        Log.Information("Importing: {userId} / {discordUserId} - Deleted artist {artistName}", user.UserId,
            user.DiscordUserId, artistName);
    }

    public async Task RenameAlbumImports(User user, string oldArtistName, string oldAlbumName, string newArtistName, string newAlbumName)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.RenameAlbumImports(user.UserId, connection, oldArtistName, oldAlbumName, newArtistName, newAlbumName);

        Log.Information("Importing: {userId} / {discordUserId} - Renamed album {oldAlbumName} by {artistName} to {newAlbumName} by {newArtistName}",
            user.UserId, user.DiscordUserId, oldAlbumName, oldArtistName, newAlbumName, newArtistName);
    }

    public async Task DeleteAlbumImports(User user, string artistName, string albumName)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.DeleteAlbumImports(user.UserId, connection, artistName, albumName);

        Log.Information("Importing: {userId} / {discordUserId} - Deleted album {albumName} by {artistName}", user.UserId,
            user.DiscordUserId, albumName, artistName);
    }

    public async Task RenameTrackImports(User user, string oldArtistName, string oldTrackName, string newArtistName, string newTrackName)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.RenameTrackImports(user.UserId, connection, oldArtistName, oldTrackName, newArtistName, newTrackName);

        Log.Information("Importing: {userId} / {discordUserId} - Renamed track {oldTrackName} by {artistName} to {newTrackName} by {newArtistName}",
            user.UserId, user.DiscordUserId, oldTrackName, oldArtistName, newTrackName, newArtistName);
    }

    public async Task DeleteTrackImports(User user, string artistName, string trackName)
    {
        await using var connection = new NpgsqlConnection(this._botSettings.Database.ConnectionString);
        await connection.OpenAsync();

        await PlayRepository.DeleteTrackImports(user.UserId, connection, artistName, trackName);

        Log.Information("Importing: {userId} / {discordUserId} - Deleted track {trackName} by {artistName}", user.UserId,
            user.DiscordUserId, trackName, artistName);
    }
}

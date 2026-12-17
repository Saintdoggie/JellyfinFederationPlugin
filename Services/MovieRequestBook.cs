using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed class MovieRequestFailure(int status) : Exception
{
    internal int Status { get; } = status;
}

internal sealed record MoviePolicy(string Server, string Binding, Guid Send, Guid Receive);
internal sealed record MovieTicket(Guid Id, Guid WireId, Guid Viewer, MovieTitle Film, string Server, Guid Route, Guid Grant,
    DateTime Created, string State, bool Seen = false);
internal sealed record MovieLedger(MoviePolicy[] Policies, MovieTicket[] Inbox, MovieTicket[] Outbox);

/// <summary>Private, bounded, atomic snapshots outside the settings API and web root.</summary>
public sealed class MovieRequestBook
{
    private readonly Lock _gate = new();
    private readonly string? _directory;
    private MovieLedger? _data;
    public MovieRequestBook() { }
    internal MovieRequestBook(string directory) => _directory = directory;
    private string FileName => Path.Combine(_directory ?? Plugin.Instance!.DataFolderPath, "movie-requests.json");

    internal MovieLedger Read()
    {
        lock (_gate)
        {
            if (_data != null) return _data;
            var file = new FileInfo(FileName);
            if (!file.Exists) return _data = new([], [], []);
            if (file.Length > 4 * 1024 * 1024) throw new MovieRequestFailure(503);
            return _data = JsonSerializer.Deserialize<MovieLedger>(File.ReadAllBytes(file.FullName)) ?? throw new MovieRequestFailure(503);
        }
    }

    // Work on immutable rows, publish only once the rename succeeds. No peer or
    // catalog operation under this lock. Expired tickets cannot be polled again.
    internal void Change(Func<MovieLedger, MovieLedger> change)
    {
        lock (_gate)
        {
            var prior = Read();
            var next = change(prior);
            if (prior == next) return;
            next = next with { Inbox = next.Inbox.Where(Recent).ToArray(), Outbox = next.Outbox.Where(Recent).ToArray() };
            if (next.Inbox.Length > 512 || next.Outbox.Length > 512 || next.Policies.Length > 128) throw new MovieRequestFailure(429);
            var path = FileName;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".new";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                File.Delete(temp);
                using (var stream = new FileStream(temp, options))
                {
                    JsonSerializer.Serialize(stream, next);
                    stream.Flush(true);
                }
                File.Move(temp, path, true);
                _data = next;
            }
            finally { File.Delete(temp); }
        }
    }

    internal static bool Recent(MovieTicket row) => row.Created > DateTime.UtcNow.AddDays(-90);
}

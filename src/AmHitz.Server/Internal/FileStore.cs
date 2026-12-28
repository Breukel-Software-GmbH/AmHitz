using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

internal sealed record StoredFile(string Name, long Size, string Sha256);

/// <summary>
/// Temporary PDF files of the running server. The names are random and are checked before every access; nothing from
/// users or clients ever gets into a path.
/// </summary>
internal sealed class FileStore
{
    private const string Extension = ".pdf";
    private const long ReservedStep = 256 * 1024;
    private static readonly TimeSpan ForeignLeftoverAge = TimeSpan.FromDays(2);
    private static readonly byte[] Signature = "%PDF-"u8.ToArray();

    private readonly IOptions<AmHitzServerOptions> _options;
    private readonly string? _root;
    private readonly Lazy<string> _directory;
    private readonly ConcurrentDictionary<string, byte> _discarded = new();

    /// <summary>Bytes set aside for files that are being written.</summary>
    private readonly Dictionary<string, long> _reserved = [];

    public FileStore(IOptions<AmHitzServerOptions> options, IHostEnvironment environment, HostAccess host)
    {
        _options = options;
        if (!string.IsNullOrWhiteSpace(options.Value.StoragePath))
        {
            var path = Path.GetFullPath(options.Value.StoragePath, environment.ContentRootPath);
            _directory = new Lazy<string>(path);
            return;
        }

        // Several installations of the same user must not clean up each other's files.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        _root = Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "AmHitz", "print-jobs");
        // The other modes would keep an exception until the next restart.
        _directory = new Lazy<string>(() => Path.Combine(_root, InstallationKey(environment.ContentRootPath, ConnectionString(host))),
            LazyThreadSafetyMode.PublicationOnly);
    }

    public string DirectoryPath => _directory.Value;

    /// <summary>
    /// Stores what <paramref name="write"/> delivers in a new file. Beyond the limit, or when the storage is full, the
    /// process stops, and the partial file is removed.
    /// </summary>
    public async Task<StoredFile> SaveAsync(Func<Stream, CancellationToken, Task> write, long maxBytes, CancellationToken ct)
    {
        CreateDirectory();
        var name = Guid.NewGuid().ToString("N") + Extension;
        try
        {
            await using var file = new FileStream(Path.Combine(DirectoryPath, name), NewFile());
            await using var target = new CheckedStream(file, maxBytes, size => Reserve(name, size));
            await write(target, ct);
            var sha256 = target.Finish();
            return new StoredFile(name, target.Position, sha256);
        }
        catch
        {
            Delete(name);
            throw;
        }
        finally
        {
            // From here on the file itself counts, if it still exists.
            lock (_reserved)
                _reserved.Remove(name);
        }
    }

    public string? GetPath(string name)
        => IsValidName(name) && Path.Combine(DirectoryPath, name) is var path && File.Exists(path) ? path : null;

    public bool Exists(string name) => GetPath(name) is not null;

    /// <summary>A running download reads to its end even if the file is deleted meanwhile.</summary>
    public FileStream? OpenRead(string name)
    {
        try
        {
            return GetPath(name) is { } path
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true)
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void Delete(string name)
    {
        try
        {
            if (GetPath(name) is { } path)
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The cleanup tries again.
        }
    }

    /// <summary>Marks files whose jobs are being deleted. The cleanup removes them once no job refers to them any more.</summary>
    public void Discard(IEnumerable<string> names)
    {
        foreach (var name in names)
            _discarded[name] = 0;
    }

    /// <summary>Removes files that no open job needs. Fresh ones stay, because their job may just be being created.</summary>
    public void DeleteUnused(IReadOnlySet<string> needed, DateTime writtenBefore)
    {
        foreach (var file in GetFiles())
        {
            if (!needed.Contains(file.Name) && (file.LastWriteTimeUtc < writtenBefore || _discarded.ContainsKey(file.Name)))
                Delete(file.Name);
        }

        foreach (var name in _discarded.Keys.Where(n => !Exists(n)))
            _discarded.TryRemove(name, out _);
    }

    public IReadOnlyList<FileInfo> GetFiles()
        => Directory.Exists(DirectoryPath)
            ? new DirectoryInfo(DirectoryPath).EnumerateFiles("*" + Extension).Where(f => IsValidName(f.Name)).ToList()
            : [];

    /// <summary>Removes what a former installation or database has left behind. Files that old belong to no open job.</summary>
    public void DeleteForeignLeftovers()
    {
        if (_root is null || !Directory.Exists(_root))
            return;

        foreach (var file in new DirectoryInfo(_root).EnumerateFiles("*" + Extension, SearchOption.AllDirectories))
        {
            if (!IsValidName(file.Name) || file.LastWriteTimeUtc > DateTime.UtcNow - ForeignLeftoverAge)
                continue;
            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Again at the next start.
            }
        }
    }

    /// <summary>Refuses early, before a document is created. What counts is the check while writing.</summary>
    public void EnsureSpace()
    {
        lock (_reserved)
        {
            if (GetFreeBytes(string.Empty) <= 0)
                throw new AmHitzException(ErrorCode.StorageFull);
        }
    }

    /// <summary>
    /// Sets space aside for a file that is growing to <paramref name="size"/>, in steps, so that not every small write
    /// has to look at the folder.
    /// </summary>
    /// <returns>Size up to which the file may grow without asking again.</returns>
    private long Reserve(string name, long size)
    {
        lock (_reserved)
        {
            var free = GetFreeBytes(name);
            if (size > free)
                throw new AmHitzException(ErrorCode.StorageFull);

            return _reserved[name] = Math.Min(free, (size / ReservedStep + 1) * ReservedStep);
        }
    }

    /// <summary>Everything that is not taken by files other than <paramref name="name"/>.</summary>
    private long GetFreeBytes(string name)
        => _options.Value.MaxStorageBytes
            - _reserved.Where(r => r.Key != name).Sum(r => r.Value)
            - GetFiles().Where(f => f.Name != name && !_reserved.ContainsKey(f.Name)).Sum(f => f.Exists ? f.Length : 0);

    internal static string InstallationKey(string contentRoot, string? connectionString)
    {
        var text = connectionString ?? string.Empty;
        try
        {
            // A new password still means the same database.
            var builder = new DbConnectionStringBuilder { ConnectionString = text };
            builder.Remove("Password");
            builder.Remove("Pwd");
            text = builder.ConnectionString;
        }
        catch (ArgumentException)
        {
            // Not in the usual format; the hash works with any text.
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{contentRoot}|{text}")))[..16];
    }

    private static string? ConnectionString(HostAccess host)
        => Task.Run(async () =>
        {
            await using var db = await host.OpenAsync(CancellationToken.None);
            return db.Context.Database.GetConnectionString();
        }).GetAwaiter().GetResult();

    private static bool IsValidName(string name)
        => name.EndsWith(Extension, StringComparison.Ordinal) && Guid.TryParseExact(name[..^Extension.Length], "N", out _);

    private void CreateDirectory()
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(DirectoryPath);
        else
            Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static FileStreamOptions NewFile()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        // On Windows the file inherits the permissions of the user's folder.
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    /// <summary>Limits the size, computes the checksum and recognizes whether the content begins like a PDF. The writer may close it;
    /// the file itself is closed by its owner.</summary>
    /// <param name="reserve">Gets the size the file is about to have and returns the size up to which it may grow.</param>
    private sealed class CheckedStream(Stream inner, long maxBytes, Func<long, long> reserve) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] _begin = new byte[Signature.Length];
        private long _size;
        private long _reserved;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _size;

        public override long Position
        {
            get => _size;
            set => throw new NotSupportedException();
        }

        public string Finish()
            => _size >= Signature.Length && _begin.AsSpan().SequenceEqual(Signature)
                ? Convert.ToHexStringLower(_hash.GetHashAndReset())
                : throw new AmHitzException(ErrorCode.NotPdf);

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Count(buffer);
            inner.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Count(buffer.Span);
            return inner.WriteAsync(buffer, ct);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void Count(ReadOnlySpan<byte> data)
        {
            if (_size + data.Length > maxBytes)
                throw new AmHitzException(ErrorCode.FileTooLarge, $"max. {maxBytes / 1024 / 1024} MB");
            if (_size + data.Length > _reserved)
                _reserved = reserve(_size + data.Length);
            if (_size < _begin.Length)
                data[..(int)Math.Min(data.Length, _begin.Length - _size)].CopyTo(_begin.AsSpan((int)_size));
            _hash.AppendData(data);
            _size += data.Length;
        }
    }
}

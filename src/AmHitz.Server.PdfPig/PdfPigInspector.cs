using System.IO.Compression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace AmHitz.Server.PdfPig;

public static class AmHitzServerBuilderExtensions
{
    /// <summary>Checks uploaded files with PdfPig before they are accepted.</summary>
    public static AmHitzServerBuilder AddPdfPigInspection(this AmHitzServerBuilder builder)
    {
        builder.Services.AddSingleton<IPdfInspector, PdfPigInspector>();
        return builder;
    }
}

/// <summary>
/// Checks whether a PDF file is readable: structure, encryption and number of pages. No page contents are read and no
/// scripts or attachments are evaluated. This is no protection against malware.
/// </summary>
public sealed class PdfPigInspector(ILogger<PdfPigInspector> logger) : IPdfInspector
{
    private const int MaxOtherCompression = 64 * 1024;

    // A running check cannot be aborted. Its slot becomes free only when it really ends.
    private readonly SemaphoreSlim _slots = new(2, 2);

    public async Task<PdfInspection> InspectAsync(string path, PdfLimits limits, CancellationToken ct)
    {
        if (!await _slots.WaitAsync(limits.Timeout, ct))
            return new PdfInspection(0, ErrorCode.PdfCheckBusy);

        var check = Task.Run(() =>
        {
            try
            {
                return CountPages(path, limits.MaxUnpackedBytes);
            }
            finally
            {
                _slots.Release();
            }
        }, CancellationToken.None);

        try
        {
            return await check.WaitAsync(limits.Timeout, ct);
        }
        catch (TimeoutException)
        {
            // Whatever the check still reports later is of no interest any more.
            _ = check.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return new PdfInspection(0, ErrorCode.PdfCheckTimedOut);
        }
        catch (CompressionLimitException)
        {
            return new PdfInspection(0, ErrorCode.PdfTooCompressed);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new PdfInspection(0, ErrorCode.PdfEncrypted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // PdfPig reports damaged files with different exceptions.
            logger.LogInformation("AmHitz: PDF not readable ({Exception}).", ex.GetType().Name);
            return new PdfInspection(0, ErrorCode.PdfUnreadable);
        }
    }

    private static PdfInspection CountPages(string path, long maxUnpackedBytes)
    {
        var content = File.ReadAllBytes(path);
        // PdfPig reads PDF 2.0, but in strict mode it refuses the version number.
        if (content.AsSpan().StartsWith("%PDF-2."u8))
            "%PDF-1.7"u8.CopyTo(content);

        // Strict: a file whose structure PdfPig can only guess counts as damaged.
        using var document = PdfDocument.Open(content, new ParsingOptions
        {
            UseLenientParsing = false,
            SkipMissingFonts = true,
            FilterProvider = new LimitedFilters(maxUnpackedBytes),
        });
        return document.IsEncrypted ? new PdfInspection(0, ErrorCode.PdfEncrypted) : new PdfInspection(document.NumberOfPages);
    }

    private sealed class CompressionLimitException : Exception;

    /// <summary>Limits how much is unpacked from compressed parts during one check.</summary>
    private sealed class LimitedFilters(long maxBytes) : IFilterProvider
    {
        private readonly IFilterProvider _inner = DefaultFilterProvider.Instance;
        private long _unpacked;

        public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) => Limit(_inner.GetFilters(dictionary));

        public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => Limit(_inner.GetNamedFilters(names));

        public IReadOnlyList<IFilter> GetAllFilters() => Limit(_inner.GetAllFilters());

        private List<IFilter> Limit(IReadOnlyList<IFilter> filters) => filters.Select(IFilter (f) => new LimitedFilter(f, this)).ToList();

        private void Count(long bytes)
        {
            _unpacked += bytes;
            if (_unpacked > maxBytes)
                throw new CompressionLimitException();
        }

        private sealed class LimitedFilter(IFilter inner, LimitedFilters limit) : IFilter
        {
            public bool IsSupported => inner.IsSupported;

            public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
            {
                if (inner is FlateFilter)
                    CountUnpacked(input);
                else if (input.Length > MaxOtherCompression)
                    // In practice structural data is always compressed with Flate.
                    throw new CompressionLimitException();
                return inner.Decode(input, streamDictionary, filterProvider, filterIndex);
            }

            /// <summary>Piece by piece in advance, because the actual filter builds the whole result in memory.</summary>
            private void CountUnpacked(Memory<byte> input)
            {
                if (input.Length <= 2)
                    return;

                var buffer = new byte[81920];
                using var source = new DeflateStream(new MemoryStream(input[2..].ToArray()), CompressionMode.Decompress);
                try
                {
                    int read;
                    while ((read = source.Read(buffer)) > 0)
                        limit.Count(read);
                }
                catch (InvalidDataException)
                {
                    // The actual filter reports the error.
                }
            }
        }
    }
}

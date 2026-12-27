using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmHitz.Client.Mac;

/// <summary>Connection to a printer in the print system of macOS, through its library.</summary>
internal sealed unsafe partial class CupsQueue : IDisposable
{
    private const string Library = "/usr/lib/libcups.2.dylib";

    /// <summary>Printers found in the network that nobody has set up.</summary>
    private const uint OnlyDiscovered = 0x1000000;

    private const int HttpContinue = 100;
    private const int FirstIppError = 0x100;
    private const int BlockSize = 32768;
    private const int ConnectTimeoutMs = 30_000;

    private readonly string _name;
    private readonly nint _connection;
    private readonly Destination* _destination;

    /// <exception cref="PrintOutputException">The print system is not running or does not know the printer.</exception>
    public CupsQueue(string name)
    {
        _name = name;

        // A connection of its own: the print system may have closed an idle one by now.
        _connection = httpConnect2(cupsServer(), ippPort(), 0, 0, cupsEncryption(), 1, ConnectTimeoutMs, null);
        if (_connection == 0)
            throw Rejected();

        _destination = cupsGetNamedDest(_connection, name, null);
        if (_destination is null)
        {
            var error = Rejected();
            httpClose(_connection);
            throw error;
        }
    }

    /// <summary>Printers that are set up; empty if the print system is not running.</summary>
    public static List<(string Name, string? DisplayName)> GetAll()
    {
        var list = new List<(string, string?)>();
        var handle = GCHandle.Alloc(list);
        try
        {
            cupsEnumDests(0, 0, null, 0, OnlyDiscovered, &Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return list;
    }

    /// <summary>Size of the sheet in points: setting of the user for this printer, else default of the printer, else A4.</summary>
    public (double Width, double Height) GetPaper()
    {
        // Not cupsGetDestMediaDefault: without a setting of the user it returns US Letter instead of the printer's default.
        foreach (var setting in new[] { GetOption("media"), GetOption("PageSize"), GetDefault("media") })
        {
            // Besides the paper, the setting may also name the tray, for example "A4,Tray1".
            foreach (var name in setting?.Split(',') ?? [])
            {
                var paper = pwgMediaForPWG(name);
                if (paper is null)
                    paper = pwgMediaForLegacy(name);
                if (paper is null)
                    paper = pwgMediaForPPD(name);
                if (paper is not null && paper->Width > 0 && paper->Height > 0)
                    return (ToPoints(paper->Width), ToPoints(paper->Height));
            }
        }

        return (ToPoints(21000), ToPoints(29700));

        static double ToPoints(int hundredthsOfMillimetre) => hundredthsOfMillimetre * 72d / 2540d;
    }

    /// <summary>Returns as soon as the print system has accepted the whole document.</summary>
    /// <param name="pdf">Pages in the size of <see cref="GetPaper"/>.</param>
    /// <exception cref="PrintOutputException">The print system does not accept the job.</exception>
    public void Print(string title, ReadOnlySpan<byte> pdf)
    {
        // The pages already fit the sheet; the printer must not scale them again.
        // The other settings are the defaults of the printer for this user.
        _destination->OptionCount = cupsAddOption("print-scaling", "none", _destination->OptionCount, &_destination->Options);
        var job = cupsCreateJob(_connection, _name, title, _destination->OptionCount, _destination->Options);
        if (job == 0)
            throw Rejected();

        var status = cupsStartDocument(_connection, _name, job, title, "application/pdf", 1);
        while (status == HttpContinue && pdf.Length > 0)
        {
            var block = pdf[..Math.Min(pdf.Length, BlockSize)];
            fixed (byte* start = block)
                status = cupsWriteRequestData(_connection, start, (nuint)block.Length);
            pdf = pdf[block.Length..];
        }

        if (status == HttpContinue && cupsFinishDocument(_connection, _name) is >= 0 and < FirstIppError)
            return;

        // If the job can no longer be cancelled, it may still be printed.
        var detail = LastError();
        var cancelled = cupsCancelJob2(_connection, _name, job, 0) is >= 0 and < FirstIppError;
        throw new PrintOutputException(cancelled ? JobFailureReason.PrinterRejected : JobFailureReason.OutcomeUnknown, detail);
    }

    public void Dispose()
    {
        cupsFreeDests(1, _destination);
        httpClose(_connection);
    }

    private string? GetOption(string name) => GetText(cupsGetOption(name, _destination->OptionCount, _destination->Options));

    private string? GetDefault(string name)
    {
        var info = cupsCopyDestInfo(_connection, _destination);
        if (info == 0)
            return null;

        try
        {
            var value = cupsFindDestDefault(_connection, _destination, info, name);
            return value == 0 ? null : GetText(ippGetString(value, 0, null));
        }
        finally
        {
            cupsFreeDestInfo(info);
        }
    }

    private static PrintOutputException Rejected() => new(JobFailureReason.PrinterRejected, LastError());

    private static string? LastError() => GetText(cupsLastErrorString());

    private static string? GetText(byte* text) => Marshal.PtrToStringUTF8((nint)text);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Collect(nint handle, uint flags, Destination* destination)
    {
        // An instance is only another set of settings for the same printer.
        if (destination->Instance is null && GetText(destination->Name) is { } name)
        {
            ((List<(string, string?)>)GCHandle.FromIntPtr(handle).Target!).Add(
                (name, GetText(cupsGetOption("printer-info", destination->OptionCount, destination->Options))));
        }

        return 1;
    }

    /// <summary>Structure of <c>cups_dest_t</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Destination
    {
        public byte* Name;
        public byte* Instance;
        public int IsDefault;
        public int OptionCount;
        public nint Options;
    }

    /// <summary>Structure of <c>pwg_media_t</c>, sizes in 1/100 mm.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Media
    {
        public byte* Pwg;
        public byte* Legacy;
        public byte* Ppd;
        public int Width;
        public int Height;
    }

    [LibraryImport(Library)]
    private static partial int cupsEnumDests(uint flags, int msec, int* cancel, uint type, uint mask,
        delegate* unmanaged[Cdecl]<nint, uint, Destination*, int> cb, nint userData);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial byte* cupsGetOption(string name, int numOptions, nint options);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsAddOption(string name, string value, int numOptions, nint* options);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial Destination* cupsGetNamedDest(nint http, string name, string? instance);

    [LibraryImport(Library)]
    private static partial void cupsFreeDests(int numDests, Destination* dests);

    [LibraryImport(Library)]
    private static partial nint cupsCopyDestInfo(nint http, Destination* dest);

    [LibraryImport(Library)]
    private static partial void cupsFreeDestInfo(nint dinfo);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint cupsFindDestDefault(nint http, Destination* dest, nint dinfo, string option);

    [LibraryImport(Library)]
    private static partial byte* ippGetString(nint attribute, int element, byte** language);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial Media* pwgMediaForPWG(string name);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial Media* pwgMediaForLegacy(string name);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial Media* pwgMediaForPPD(string name);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsCreateJob(nint http, string name, string title, int numOptions, nint options);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsStartDocument(nint http, string name, int jobId, string docname, string format, int lastDocument);

    [LibraryImport(Library)]
    private static partial int cupsWriteRequestData(nint http, byte* buffer, nuint length);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsFinishDocument(nint http, string name);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsCancelJob2(nint http, string name, int jobId, int purge);

    [LibraryImport(Library)]
    private static partial byte* cupsLastErrorString();

    [LibraryImport(Library)]
    private static partial byte* cupsServer();

    [LibraryImport(Library)]
    private static partial int cupsEncryption();

    [LibraryImport(Library)]
    private static partial int ippPort();

    [LibraryImport(Library)]
    private static partial nint httpConnect2(byte* host, int port, nint addrlist, int family, int encryption, int blocking, int msec, int* cancel);

    [LibraryImport(Library)]
    private static partial void httpClose(nint http);
}

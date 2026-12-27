namespace AmHitz;

/// <summary>Why the server refused a call. The names are part of the contract.</summary>
public enum ErrorCode
{
    // 400
    InvalidRequest,
    ContractUnsupported,
    RequestHeaderMissing,
    ChecksumMismatch,
    NoFile,
    NotPdf,
    PdfUnreadable,
    PdfEncrypted,
    PdfEmpty,
    PdfTooManyPages,
    PdfTooCompressed,
    PdfCheckTimedOut,
    UploadsDisabled,

    // 401
    NotSignedIn,
    DeviceTokenInvalid,

    // 403
    HttpsRequired,
    PairingCodeInvalid,
    UserInactive,
    PrinterUnavailable,
    PrinterNotShared,
    DownloadTokenInvalid,

    // 404
    JobNotFound,
    DeviceNotFound,

    // 409
    IdempotencyKeyInUse,
    AlreadyStarted,
    NotStarted,
    AlreadyFinished,
    ReceiptMismatch,
    ConcurrentChange,

    // 410
    JobExpired,
    FileMissing,
    OutcomeUnknown,

    // 413
    FileTooLarge,

    // 423
    WriteRefused,

    // 429
    TooManyPairingAttempts,
    TooManyJobs,
    TooManyWaitingJobs,
    TooManyDownloads,

    // 503
    StorageFull,
    PdfCheckBusy,
}

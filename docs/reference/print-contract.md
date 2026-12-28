# Print contract, version 1

HTTP contract between the server and a print client. The client polls; the server never opens a connection.

## Basics

- Base path of the device endpoints: `/amhitz/print/device`. The host may put a prefix in front. The client gets the server address including that prefix. If a user enters the address of a page below it and the answer to `POST /pairing` does not come from AmHitz, the client tries the folders above it on the same host and keeps the address that answers. A fixed address is used as it is.
- HTTPS is required except for direct connections from the same computer. Behind a reverse proxy, the scheme counts that the host accepts from a proxy it trusts. The host can switch this off.
- JSON in camelCase, enums as strings, times in UTC (ISO 8601), ids as GUIDs in the form `00000000-0000-0000-0000-000000000000`.
- `Authorization: Bearer <device token>` on every call except pairing. Tokens never appear in addresses or logs.
- `X-AmHitz-Contract: 1` on every call. If the server does not support the version or the header is missing, it answers 400 with `contractUnsupported`. The client then stops printing, asks for an update and polls only once a minute, in case the other version was temporary.

Errors:

```json
{ "code": "printerNotShared", "detail": null }
```

`code` is stable and translated by the client. `detail` is optional technical text and never contains a token or code. An unknown code is handled by its HTTP status. The user endpoints also send `message`, a text for the user in the language that the host has set for the request.

## Device endpoints

| Call | Body | Answer |
|---|---|---|
| `POST /pairing` (no token) | `code`, `installationId`, `deviceName`, `platform`, `clientVersion` | `deviceId`, `token`, `tokenExpiresAt`, `userName`, `groupName`, `pollIntervalSeconds`, `contract` |
| `DELETE /pairing` | – | 204 |
| `POST /token` | – | `token`, `expiresAt` |
| `PUT /printers` | list of `name`, `sharing` | 204 |
| `GET /jobs` | – | `pollIntervalSeconds`, `tokenExpiresAt`, `contract`, `jobs` |
| `POST /jobs/{id}/accept` | – | `downloadToken`, `expiresAt` |
| `GET /jobs/{id}/file` with `X-AmHitz-Download-Token` | – | PDF |
| `POST /jobs/{id}/start` | `printRunId`, `sha256` | 204 |
| `POST /jobs/{id}/receipt` | `handedOver`, `printRunId`, `reason`, `detail` | 204 |

A job contains `id`, `title`, `printer`, `status`, `size`, `sha256`, `expiresAt` and `printRunId`.

- `installationId` is a GUID the client creates once and keeps. `deviceId` identifies the pairing on the server.
- `platform` is free text for display. The server does not act on it.
- `sharing`: `none`, `owner` or `group`. New printers start with `none`. It is changed only at the client: in the print window by the user, and in the shell by the page of the application after the user confirms an extension, see the [bridge contract](bridge-contract.md#sharing). The server has no call for it.
- `PUT /printers` replaces the whole list. Names are unique.

### Pairing and token

- A code has the form `XXXX-XXXX`, works once and is valid for 10 minutes. Only the latest code of a user counts.
- Pairing the same installation again with the same user and group keeps `deviceId`; the old token stops working at once. Another user or group gets an own entry.
- After `POST /token` the old token stays valid until the new one is used for the first time. A lost answer locks nobody out.
- If the user or the group becomes inactive, the token is refused for as long as this lasts.
- On 401 with a `code` the client stops polling and asks for a new pairing. Without a `code` the answer comes from somebody else, for example a proxy, and the client tries again like after a network error.

## Job status

| Status | Meaning |
|---|---|
| `waiting` | created, not fetched |
| `accepted` | the client has asked for the file |
| `started` | the server has confirmed the print run |
| `handedOver` | the print system of the computer has taken the document |
| `failed` | finished without a confirmed handover, see `reason` |
| `expired` | not started in time |

No status says "printed".

Values for `reason`: `outcomeUnknown`, `interrupted`, `printerNotShared`, `printerMissing`, `printerRejected`, `fileUnreadable`, `fileMissing`, `tooManyDownloads`, `deviceRemoved`, `other`.

A client leaves a job with an unknown status alone and processes the others. An unknown reason is read as `other`. `interrupted` means that the client was stopped after the start but certainly before the handover, so nothing was printed.

`outcomeUnknown` must be shown prominently: the document may be lying in the printer. A later receipt still corrects the job.

## No duplicate print

The server accepts `start` for a job with **one** `printRunId` only. For the client:

1. Create a new `printRunId` and **store it permanently** before calling `start`.
2. Print only after exactly 204. Any other success does not come from the server and confirms nothing. If the answer was lost, repeat the call with the same id.
3. Record locally that the handover begins, print, store the result, then send the receipt. Repeat the receipt until the server accepts it with exactly 204 or refuses it for good. A refusal has a `code`; the same status without one comes from somebody else, for example a proxy.
4. A job that arrives **with** a `printRunId` has already been started. Never print it. If the local store knows this `printRunId`, send only the receipt: `handedOver: true` if the store says so, `false` with `interrupted` if it proves that the handover never began, `false` with `outcomeUnknown` if the client was stopped during the handover. If the store does not know it, send **nothing**: a receipt is final, and another client may still know the outcome.

If something fails before `start`, the client sends a receipt with `handedOver: false`, without `printRunId`, and with a reason. If no receipt arrives within five minutes after the start, the server sets `failed` with `outcomeUnknown`.

## Status codes

| Code | Meaning | Client |
|---|---|---|
| 400 | invalid data, wrong checksum, unsupported contract | do not repeat unchanged; load again after a wrong checksum |
| 401 | token invalid, expired or revoked | with a `code`: stop polling, pair again |
| 403 | not allowed: wrong code, sharing withdrawn, download token used, no HTTPS | show the reason |
| 404 | job does not belong to this device | drop it |
| 409 | already started or finished | do not print |
| 410 | expired or file gone | drop it |
| 413 | body too large | do not repeat |
| 423 | the host's write gate refuses at the moment | keep polling with growing intervals |
| 429 | too many attempts | wait at least one minute |
| 503 | overloaded | repeat later |

After network and server errors the client doubles its interval up to 60 seconds. The first success resets it.

The codes in detail:

| HTTP | `code` |
|---|---|
| 400 | `invalidRequest`, `contractUnsupported`, `requestHeaderMissing`, `checksumMismatch`, `noFile`, `notPdf`, `pdfUnreadable`, `pdfEncrypted`, `pdfEmpty`, `pdfTooManyPages`, `pdfTooCompressed`, `pdfCheckTimedOut`, `uploadsDisabled` |
| 401 | `notSignedIn`, `deviceTokenInvalid` |
| 403 | `httpsRequired`, `pairingCodeInvalid`, `userInactive`, `printerUnavailable`, `printerNotShared`, `downloadTokenInvalid` |
| 404 | `jobNotFound`, `deviceNotFound` |
| 409 | `idempotencyKeyInUse`, `alreadyStarted`, `notStarted`, `alreadyFinished`, `receiptMismatch`, `concurrentChange` |
| 410 | `jobExpired`, `fileMissing`, `outcomeUnknown` |
| 413 | `fileTooLarge` |
| 423 | `writeRefused` |
| 429 | `tooManyPairingAttempts`, `tooManyJobs`, `tooManyWaitingJobs`, `tooManyDownloads` |
| 503 | `storageFull`, `pdfCheckBusy` |

## User endpoints

Optional; the host decides whether to map them. Base path `/amhitz/print`. They need a signed-in user, and changing calls also need the header `X-AmHitz-Request: 1` as protection against cross-site requests.

| Call | Purpose |
|---|---|
| `GET /targets` | active printers the user may use |
| `GET /jobs` | the user's own jobs |
| `POST /jobs/upload?deviceId=&printer=&idempotencyKey=&title=` | print an uploaded PDF. The target is in the query so that it is checked before the body is read. |
| `POST /jobs/test-page` | print the test page |
| `POST /pairing-codes` | create a code |
| `GET /devices`, `DELETE /devices/{id}` | the user's own devices |

An upload that is too large is answered with 413. The same `idempotencyKey` returns the existing job instead of a second one.

There is no endpoint for the application's own documents, because only the application knows them. It creates those jobs in its own code, see the [public API](public-api.md).

## Changes to the contract

New optional fields, status values, reason codes and error codes do not need a new version. A new status may only be used for jobs that an older client can leave alone. A changed meaning, a changed type or a removed field does.

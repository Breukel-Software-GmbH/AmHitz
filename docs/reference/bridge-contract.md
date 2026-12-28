# Bridge contract, version 1

Contract between a web page and the shell that shows it. Print jobs, files and device tokens never pass through the bridge.

## For the page

The shell provides `window.amhitz` before the page's scripts run. In a normal browser it is missing.

```js
if (window.amhitz) {
  const shell = await amhitz.connect([1]);
  if (shell.capabilities.includes('printing.pair')) {
    amhitz.on('printing.changed', refresh);
    const status = await amhitz.invoke('printing.status');
  }
}
```

| Member | Meaning |
|---|---|
| `connect(versions)` | negotiates the version. Nothing else works before it. |
| `invoke(method, data?, timeoutMs?)` | returns a promise. It rejects with an `Error` that has a `code`. |
| `on(event, handler)` | listens to an event and returns a function that stops it |

`connect` returns `version`, `app` (`name`, `version`), `platform`, `deviceName` and `capabilities`. A page offers a function only if it is listed in `capabilities`.

## Who can reach the bridge

Allowed is exactly one origin: scheme, host and port of the configured server. The shell checks the sender reported by the web view for **every message**, not only when loading.

| Sender | Behaviour |
|---|---|
| main document of the main window, allowed origin | answered |
| any other origin, including another port or scheme | dropped without an answer |
| frame, even with the allowed origin | cannot reach the bridge |
| secondary window opened by the page | cannot reach the bridge |
| document that has been left | its answer is dropped; negotiation starts again |

`window.amhitz` is only a convenience. A script could imitate or bypass it, so it is not part of the protection.

The protection separates origins, not parts of one application. A frame with the allowed origin can run scripts in the main document, as in any browser, and reach the bridge that way.

### Navigation

| Target | Behaviour in all windows |
|---|---|
| allowed origin, `about:blank` | shown |
| other `http`, `https` or `mailto` address | opened in the default browser or mail program after a click, otherwise nothing |
| any other scheme | nothing |

This also applies to redirects. Certificate errors cannot be skipped. On Windows a foreign server may still see a request for a cancelled navigation, because Chromium sends it while the shell decides. The answer is neither shown nor executed.

## Messages

`window.amhitz` hides the transport. The messages are:

```json
{ "id": "7", "method": "printing.setSharing", "data": { "printer": "Hall", "sharing": "group" } }
{ "id": "7", "ok": true, "data": { "deviceId": "…", "notice": null, "printers": [] } }
{ "id": "7", "ok": false, "error": { "code": "invalid" } }
{ "event": "printing.changed" }
```

- A message has at most 4096 characters, an `id` 1 to 64.
- A message without a readable `id` and `method`, or with duplicate fields, gets no answer. Wrong types and missing fields inside `data` give `invalid`. Unknown fields are ignored.
- Default timeouts: 3 s for `connect`, 10 s for other calls. Pairing waits for the user until the code expires. `printing.setSharing` also waits for the user when it extends a sharing; pass a longer timeout for it as for pairing.

## Methods

| Method | Data | Answer |
|---|---|---|
| `hello` (used by `connect`) | `versions` | see above |
| `printing.status` | – | `deviceId`, `notice`, `printers` with `name` and `sharing` |
| `printing.setSharing` | `printer`, `sharing` | as `printing.status` |
| `printing.pair` | `code`, at most 20 characters | as `printing.status` |

`deviceId` is `null` while the computer is not paired. `notice` is `null` or one of the codes `tokenRejected`, `tokenUnreadable`, `serverUnreachable` and `updateRequired`. `printing.setSharing` accepts only printers that exist at that moment.

The event `printing.changed` carries no data; the page asks for the status again.

## Pairing

1. The page gets a pairing code from the server and passes it to `printing.pair`.
2. The shell asks the user in a dialog outside the web page. Without this, an injected script could connect the computer to a foreign account.
3. The shell exchanges the code for a token at the configured server and stores it protected.

Pairing does not allow the page to extend the sharing of a printer. Every extension needs the user's agreement in a dialog outside the web page, see [Sharing](#sharing). The user sees the sharing in the print window and can withdraw it there.

The token never appears in an answer, and the code never appears in an error. The shell does not know who is signed in to the page. A page should compare `deviceId` with the devices of its user before showing printers.

## Sharing

`printing.setSharing` may reduce or keep a printer's sharing without a question. Extending a sharing (`none` to `owner` or `group`, `owner` to `group`) requires the user's confirmation in a dialog outside the web page:

- If the user declines, the call fails with `declined` and the sharing does not change.
- While a question of the print module is open (pairing or extending a sharing), another question fails with `busy`.
- Every script of the page can request a change, but the shell asks before every extension.

## Error codes

| Code | Meaning |
|---|---|
| `invalid` | data is missing or wrong, or the printer is unknown |
| `versionUnsupported` | no common version |
| `notConnected` | `connect` is missing or failed |
| `unknownMethod` | this shell does not know the method |
| `busy` | the module is already working on such a request |
| `declined` | the user said no; not an error to show |
| `failed` | the operation failed, for example because the server was unreachable |
| `timeout` | no answer in time; created by `window.amhitz` itself |

The page treats unknown codes like `failed`. If the versions do not match, printing itself continues, because the shell fetches its jobs independently of the page.

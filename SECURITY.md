# Security

## Report a vulnerability

Please do not open a public issue. Report it privately on GitHub: open the [Security tab](https://github.com/Breukel-Software-GmbH/AmHitz/security) of this repository and choose **Report a vulnerability**. Only you and the maintainers can see the report.

If you cannot use GitHub, you can report the vulnerability by email to [posteingang@breukel.com](mailto:posteingang@breukel.com); please do not open a public issue.

Helpful are:

- the affected package and version, and the operating system
- what an attacker can do, and what they need for it
- steps or a small example that shows it

Please leave out real device tokens, pairing codes and documents.

AmHitz is maintained by a small team, so there is no guaranteed response time. We discuss the report with you there, and publish an advisory together with the fixed version.

## Supported versions

Fixes go into the latest published version. Older previews do not receive any.

## What to look at

Pairing, device tokens, access to print files and the bridge between page and shell are the sensitive parts. The intended rules are in the [print contract](docs/reference/print-contract.md) and the [bridge contract](docs/reference/bridge-contract.md).

# Measuring Windows signups

Use Google Ads to review campaigns, ads and conversion actions. InfiniteGPU has no advertising dashboard or user lookup route. The API keeps a short-lived first-party attribution record for linking events and handling withdrawal.

## Consent and attribution

* Until the visitor accepts the bottom banner, the website sends no attribution requests. Declining keeps the regular MSI download. Cookie settings in the footer lets a visitor withdraw on that browser and delete the associated record. Previously transmitted events can remain in Google Ads.
* A tagged visit with consent records a random browser identifier, the landing path and an allowlist of campaign parameters. The API stores digests of the browser identifier and download code. It retains up to 30 visits for 90 days from the first recorded visit.
* The download link suggests the usual filename with a random 32-hex-character suffix. The MSI URL, bytes and signed release manifest stay the same. Keep the link on the same origin and avoid a Content-Disposition filename that would override the browser suggestion. The download event measures the click. It cannot confirm that the file finished downloading.
* On first launch the Windows client checks the installed product's source name, user profile and installation time. The code passes to the registration page in a URL fragment, which is removed immediately. It expires on the server after 24 hours and a successful registration consumes it once. A later download replaces the earlier code. Registration works without a match.
* Renaming the installer, downloading outside the user profile, switching devices, launching offline or leaving the registration page can interrupt attribution. There is no IP matching, fingerprinting or manual code entry.
* Every five minutes the API reconciles account activity and expires old sessions. For each eligible event it selects the latest preceding Google click identifier and uses a stable transaction ID for retries. Sharing, earnings and payouts remain internal. Google receives no account IDs, email addresses, balances or payout amounts. Personalization is disabled.

## Server settings

Use a secret store or deployment settings. Keep all credentials out of source, web assets, desktop installers, command arguments and logs.

| Setting under `Acquisition__Google__` | Purpose |
| --- | --- |
| `Enabled` | Enable delivery after validating the configuration. Default is off. |
| `CustomerId` | Ten digits without punctuation. |
| `ClientId`, `ClientSecret`, `RefreshToken` | OAuth credentials scoped to Data Manager for an authorized Google Ads user. |
| `Actions__signup` | New account registration. |
| `Actions__download`, `Actions__launch` | Download click and first attributed registration page opening. |
| `Actions__connected`, `Actions__completed` | First provider connection and completed provider work. |
| `Actions__requested` | First completed requester task. |

Use the numeric Google Ads conversion action IDs. Keep campaign setup scripts and their history in Google Ads. Check the [Data Manager API](https://developers.google.com/data-manager/api/reference/rest/v1/events/ingest) with `validateOnly` before enabling delivery. Successful validation checks the request structure. Use Google Ads diagnostics after real traffic starts to verify click matching.

## Release checks

1. Apply the acquisition migration and deploy the API. Confirm readiness and the public origin allowlist.
2. Build the MSI and verify the release manifest signature, download size and hash. Publish the versioned file before the signature and manifest.
3. Deploy the web application and public pages with matching versioned assets. Refresh the public cache. Verify the installer filename with and without consent.
4. Run `dotnet run --project tests/InfiniteGPU.ExecutionTests -- --acquisition` with the local test database. In `frontend`, run `npm run test:landing` and `node tests/acquisition.browser.mjs`. These tests use fixtures. Do not send test conversions to the live account.

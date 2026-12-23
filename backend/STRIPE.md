# Stripe setup for InfiniteGPU

The frontend confirms cards with Stripe.js. The backend creates and retrieves payment intents, creates Express onboarding links, transfers earned funds and handles signed notifications. Use a separate sandbox when testing the integration. A live API key can move real funds.

## Credentials and destinations

1. Build the React frontend with `VITE_STRIPE_PUBLISHABLE_KEY` from the correct Stripe account and mode. The server does not read `Stripe__PublishableKey`.
2. Create a [restricted server key](https://docs.stripe.com/keys) with the permissions below. Store it as `Stripe__SecretKey` in the API environment.
3. In [Stripe Workbench](https://dashboard.stripe.com/webhooks), check for an existing destination for each event source before creating another. Use **Webhook endpoint** and **Snapshot** for both. The handler consumes the event's complete `data.object`, as described in [Stripe event formats](https://docs.stripe.com/events/how-events-work#event-formats).
4. Set the destination URL to `https://api.infinite-gpu.scalerize.fr/api/webhooks/stripe` for the public deployment. For other environments, replace the origin with the API's HTTPS origin. Keep the path unchanged.
5. Reveal the signing secret on each destination. Store the two different `whsec_` values in the API settings shown below. Never add them to the browser, source control, screenshots or request logs. Use the actual destination secrets for delivery from Stripe. A local forwarding session has its own secret.

| Event source | Select these events | API environment variable |
| --- | --- | --- |
| Your account | `payment_intent.succeeded`, `charge.refunded`, `transfer.created`, `transfer.reversed` | `Stripe__WebhookSecret` |
| Connected accounts | `payout.paid`, `payout.failed`, `payout.canceled` | `Stripe__ConnectWebhookSecret` |

Keep the API key and frontend publishable key in the same mode and account. A mismatch in checkout mode returns HTTP 503 before the request creates a payment. Set `Frontend__BaseUrl` to the HTTPS origin serving [stripe-connect.html](../frontend/public/stripe-connect.html). Connect returns users to this page to finish in the desktop app. Refresh the Azure settings view before editing to avoid overwriting recent changes.

## Permissions used by the backend

The [gateway](InfiniteGPU.Backend/Features/Finance/Infrastructure/StripeGateway.cs) uses a platform key. It sets the [connected account context](https://docs.stripe.com/connect/authentication) only for the manual payout steps.

| Scope | Stripe resource | Access needed |
| --- | --- | --- |
| Platform | Payment Intents | Write, including retrieval |
| Platform | Accounts | Write, including retrieval of Express accounts |
| Platform | Account Links | Write for onboarding |
| Platform | Transfers | Write for provider settlements |
| Connected accounts | Balance | Read for manual USD payouts |
| Connected accounts | Payouts | Write for manual USD payouts |

Start with other permissions disabled. The backend receives refund and reversal notifications and has no API call to initiate them. It does not create webhook endpoints. Automated bank payouts follow the connected account's Stripe schedule. Review old balances and account links before enabling a live environment that previously used test data.

## Verification

Run the following checks from the repository root with .NET 11 and SQL Server LocalDB. They use synthetic accounts, signed fixture events and a fake payment gateway.

```powershell
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --finance
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --stripe-mode
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --compatibility
```

Check event deliveries in Stripe for each source. A valid handled event returns HTTP 200. The handler can also acknowledge events unrelated to InfiniteGPU. For a relevant operation, reconcile its task, payment or settlement with the ledger. An HTTP response alone does not establish that funds moved.

| Response | Check |
| --- | --- |
| 400 | Event mode, snapshot fields and JSON format |
| 401 | Destination secret, correct account source, [original request body and signature](https://docs.stripe.com/webhooks/signature) |
| 409 | Account or amount mismatch, delayed local state or payment requiring reconciliation |
| 413 or 429 | Payload size or webhook concurrency |
| 503 | Missing server configuration or temporary unavailability |

For a failed or canceled manual payout, the application retains the reservation pending reconciliation. A confirmed complete transfer reversal releases the funds once. Repeating a notification must not create another credit. See the [notification handler](InfiniteGPU.Backend/Features/Finance/Handlers/StripeNotificationHandler.cs) and [signed payout checks](../tests/InfiniteGPU.DispatchTests/PayoutScenarios.cs).

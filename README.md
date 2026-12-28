# Shop order link

Puts paid Shopify orders and refunds into an accounting system: one invoice per order, one credit note per refund, and a clear list of anything that needs a person.

**This is a sample project on made-up data, not client work.** The shop and the accounting system are stand-ins included here, so you can run everything on one computer without an account anywhere. It hasn't been connected to a real shop or a real accounting system, and it hasn't been deployed to Azure.

![How an order reaches the accounts](docs/how-it-works.png)

## What it does

- **Checks every message.** Shopify signs its webhooks, and anything with a wrong signature is refused.
- **Saves first.** Each message is kept as it arrived, then queued, so Shopify gets its answer within the five seconds it allows.
- **Never makes a second invoice.** Shopify can send the same order twice, and an accounting system can save an invoice and still answer with an error. Both end with one invoice.
- **Waits when the accounts are down.** It tries again after 1 minute, 5 minutes, 15 minutes, 1 hour and 4 hours.
- **Asks a person when waiting won't help.** An unknown item, or an order whose lines don't add up to its total, goes on a page with the reason and a "Try again" button.
- **Checks both sides every day.** An order or refund whose webhook got lost is found and sent through. A difference in money is reported and never changed.

![Orders that need a person, with the reason](docs/a-failure-handled.png)

## Run it

You need Docker.

```
docker compose up --build
```

- Status page: http://localhost:7071/api/status?code=demo-key-for-this-computer-only
- Stand-in accounts: http://localhost:5080

Then send orders and break things with [requests.http](requests.http), which opens in Visual Studio or VS Code.

## Tests

66 tests. 54 need only the .NET 10 SDK:

```
dotnet test
```

The other 12 use the real Azure Functions host and Microsoft's storage emulator. Start those with `docker compose up --build`, set two variables and run the same command:

```
AZURITE_CONNECTION=UseDevelopmentStorage=true
ORDERLINK_URL=http://localhost:7071
```

GitHub runs all of them on every push.

## How it is built

| Part | What it is |
| --- | --- |
| `src/OrderLink.Functions` | The Azure Functions app (.NET 10, isolated worker): HTTP, queue and timer triggers, and the status page |
| `src/OrderLink.Core` | The rules: signature, reading orders, making invoices, retries, the daily check, storage |
| `src/OrderLink.StandIns` | The stand-in shop and accounting system, and the switches that break them |
| `tests/OrderLink.Tests` | All the tests |

It stores messages and check reports in Blob Storage, work in a Storage queue, and the state of each order in Table Storage.

### Choices worth knowing

- **What makes an order unique is its number inside the message.** Shopify's signature covers the message but not its headers, so the webhook id in the header isn't trusted for this.
- **Look, then write, with a reference the accounts accept only once.** The look catches an earlier try whose answer got lost. The unique reference catches two copies running at the same moment. An accounting system without unique references would need a lock per order here.
- **Nothing is invoiced unless it adds up.** The lines have to come to the shop's own total, to the cent. Import duties and cash rounding aren't mapped, so those orders go to a person.
- **A refund can arrive before its order.** It waits and tries again. If its money hasn't reached the customer yet, the daily check finishes it later.
- **No customer details go into the accounts.** All sales go to one customer, "Online shop sales". The saved messages do hold customer details.

## Before using it for a real shop

1. **Accounting system:** write one class that implements `IAccounting` for the system you use. Everything else stays.
2. **Shopify app:** it needs the `read_orders` scope and webhooks for `orders/paid` and `refunds/create`, version 2026-10. The daily check gets its access token with the client credentials grant, which Shopify allows only when the app and the shop belong to the same organization. Without wider permission Shopify shows only the last 60 days of orders.
3. **Azure:** set the values in `local.settings.example.json` as app settings, and keep the two secrets in Key Vault. Choose a plan that keeps one instance ready, because a cold start can take longer than Shopify's five seconds.
4. **Saved messages:** add a storage rule that deletes the `inbox` container's files after as long as you need them.
5. **Status page:** it is protected by a function key in the address. Put it behind a sign-in if more than one person uses it.
6. **Accounts and tax:** agree the account codes, and whether invoice dates follow UTC as they do here or the shop's own time zone.

## Sources

- [Verify webhook deliveries](https://shopify.dev/docs/apps/build/webhooks/verify-deliveries) and [HTTPS webhook delivery](https://shopify.dev/apps/webhooks/https), Shopify
- [Order](https://shopify.dev/docs/api/admin-rest/latest/resources/order) and [Refund](https://shopify.dev/docs/api/admin-rest/latest/resources/refund) formats, Shopify

The GraphQL queries were checked against Shopify's published schema for version 2026-10.

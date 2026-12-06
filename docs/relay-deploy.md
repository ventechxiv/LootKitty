# Deploying the LootKitty relay (Cloudflare, free plan)

The relay is the small server that lets a party share one session. It runs on Cloudflare Workers + Durable Objects
(`relay/`). You deploy it once, with your own Cloudflare account; every LootKitty player then uses it for free.

You do every step that involves your account. Nobody else needs your Cloudflare login, and it never goes into the plugin.

## Once: deploy

1. Create a free Cloudflare account at dash.cloudflare.com (no payment method is needed for the free plan).
2. In a terminal:
   ```powershell
   cd relay   # inside the LootKitty folder
   npm install
   npx wrangler login
   ```
   `wrangler login` opens your browser so you can allow wrangler to use your account.
3. Deploy:
   ```powershell
   npx wrangler deploy
   ```
   Wrangler prints the address, for example `https://lootkitty-relay.<your-subdomain>.workers.dev`. The first deploy
   may ask you to choose a `workers.dev` subdomain.
4. Check it:
   ```powershell
   curl.exe https://lootkitty-relay.<your-subdomain>.workers.dev/v1/health
   ```
   Expected: `{"service":"lootkitty-relay","protocol":1}`.
5. Put the address into LootKitty: Settings → Privacy → Relay address. Once the address is final it is built into the
   plugin (`RelayDefaults.Url` in `SessionController.cs`) so players don't have to type it.

## Updating

After relay changes: `npm test` in `relay/`, then `npx wrangler deploy` again. Rooms keep their data across deploys.
A protocol change must keep old clients working or bump the protocol version (`docs/protocol.md`).

## Limits and watching usage

Free plan (checked 2026-12-06): 100,000 requests a day and 13,000 GB-s of Durable Object time a day; when exceeded, the
relay stops until 00:00 UTC. Then creating a session fails with a message, and open sessions show "offline,
reconnecting" and catch up after the reset. Keep-alive pings cost nothing (answered without waking the room), and an
idle room hibernates.

Usage: Cloudflare dashboard → Workers & Pages → `lootkitty-relay` → Metrics, and Storage & Databases → Durable Objects.
If it gets close to the limits, the Workers Paid plan (US$5/month) raises them a lot.

## Testing without deploying

`npm run dev` in `relay/` runs the relay at `http://127.0.0.1:8787` on your PC. Set that as the relay address to try
creating, reloading and ending a multiplayer session alone. Other players' PCs can't reach it; for a real party test,
deploy.

`npm test` runs the relay's own tests. With the dev relay running, the C# end-to-end test (8 clients) runs too:
```powershell
$env:LOOTKITTY_RELAY="http://127.0.0.1:8787"; dotnet test LootKitty.slnx
```

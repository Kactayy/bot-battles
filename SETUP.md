# Getting other coaches into Bot Battles

Everything needed for local accounts, training, ranked play, leaderboards, and tournaments is implemented. No external account, database subscription, API key, or paid service is required to try it.

## On this computer

1. Run `npm run dev` and open `http://127.0.0.1:5173`.
2. Create your own account from the home page. Choose a password you can remember: password recovery is not implemented in this alpha.
3. On the first account, open **Train** and click **Import my original fighters** to bring Arrow and the previous saved versions into your account. The old local state file is retained as a backup.
4. For a second coach, use a different browser profile/private window and create another account. Each session owns its own fighters.
5. Both accounts choose **Ranked → Queue my AI**. The server runs the pair automatically; review both legs from the resulting match card.
6. For a tournament, create one under **Tournaments**, enter at least two accounts, and have the host start the bracket. No payment or entry fee is involved.

## Invite people on your private network

Only these manual steps are needed to let another device reach your computer:

1. Stop the development server. Run `npm run build`, then `npm run start:lan`.
2. Find this computer's local IPv4 address in Windows network settings (for example `192.168.1.25`). Share `http://YOUR-LOCAL-IP:5080` with testers on the same private network.
3. If Windows prompts, allow the server on **private networks only**. Do not forward a router port for this HTTP test server.
4. Testers create their own accounts and queue/enter the same tournament. Leave the server process running for jobs to finish.

This private-network mode uses HTTP. Use test-only passwords on a trusted network. It is not the public deployment configuration.

## External choices before a public beta

These require your hosting/domain choices and credentials, so they have not been provisioned:

1. Choose a domain and a Windows host for this current Windows Python environment. Start with one app instance and persistent storage. No cloud compute has been purchased.
2. Configure HTTPS and WebSocket forwarding through the host's reverse proxy. Keep the app bound to loopback behind it, preserve the public Host header, configure trusted forwarded headers as needed, and serve client/API from the same origin. Verify secure session cookies before accepting real user credentials.
3. Plan the .NET target/runtime upgrade before public launch. This project targets .NET 9; its support ends November 10, 2026. .NET 10 LTS is supported until November 14, 2028, according to [Microsoft's support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core). Rerun all tests after upgrading.
4. Add verified account recovery (choose an email provider), operator access, account/compute limits, and abuse controls. Agree on a policy for collusion and multiple accounts before treating Elo as a meaningful public competition.
5. Set up scheduled backups, restore checks, monitoring, and process restart supervision. Move to a shared database/queue architecture before running multiple server instances. SQL Server remains a possible later deployment choice; this alpha runs on SQLite.

## Preserve the data

Stop the app cleanly and back up the **entire `data` directory**, plus the starter `models` directory and the application code. Keep any SQLite `-wal`/`-shm` companions that are present with the database. The database alone does not contain model weights or replay files. Restore these together on the same application/rules version.

`data/studio/state.json` is the original migration backup, not the active database. Editing it after the first database import will not change the current studio.

## Verification

Build with `npm run build` and `npm run build:worker`. In a separate terminal run `npm run test:server`, then:

```text
npm test
npm run test:inference
npm run test:integration
npm run test:studio
npm run test:platform
```

The account/competition tests use the separate SQLite file `data/integration-platform.db` and public dummy test credentials. They retain test models/replays for inspection but do not add coaches or ratings to the real `platform.db`. Do not point these tests at a production server.

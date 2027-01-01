# Custom server demo

## Registration

Registration is the library's own `/api/auth/register`: a new account confirms its address through the link the server prints to its console. Because this is a demo whose emails never leave the console, `Auth:AutoConfirmEmailDomains` in `appsettings.json` lists `example.com`, so an `@example.com` address can sign in straight away; do not copy that setting into a real deployment.

## Browser test

With the server running and its output written to a file (`dotnet run --urls http://localhost:8080 | tee server.log`), run `npx playwright install chromium` once and then `DEMO_SERVER_LOG=../server.log npm run test:e2e`, both from `login-app/`.

## Client secrets

`appsettings.json` ships `Clients[].ClientSecret` **empty on purpose**.

A literal secret in this file is baked into the published demo image and runs on the public demo
server, which makes it a working `client_credentials` credential held by anyone who pulls the image.
Supply it at run time instead:

```bash
docker run -e Clients__0__ClientSecret="$(openssl rand -base64 32)" …
```

The seeder creates a client without a secret when none is supplied or pre-hashed, so the demo starts
and that client simply cannot authenticate until you provide one.

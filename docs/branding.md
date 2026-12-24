---
layout: default
title: Branding
---

# Branding the Login UI

The login SPA is runtime-configurable via a `branding.json` file served from the web root. No rebuild is required, just mount your config and assets.

## How It Works

On startup, the SPA fetches `/branding.json`. If the file doesn't exist or is unreachable, defaults are used. (A host server can also inline the config as a `<script type="application/json" id="authagonal-boot">` boot payload; when present, the SPA reads it instead of fetching.) The config controls:

- Application name (shown in the header and page title)
- Logo image, with an optional per-mode background "chip"
- Primary color (buttons, links, focus rings), with an optional dark-mode variant
- Page and card background colors, per mode
- Forgot password and registration link visibility
- Dark mode default (light / follow OS / dark)
- Language selector options
- The "Powered by Authagonal" footer
- Custom CSS for deeper styling

A host with several apps can give an OAuth client its own look with a [branding set](#branding-sets).

## Organisation Name

On a multi-tenant host that resolves an organisation for the request (e.g. a custom domain pinned
to one customer), the `authagonal-boot` payload can carry a third member alongside `branding` and
`providers`:

```json
{
  "branding": { "appName": "Acme Corp", "...": "..." },
  "providers": {
    "providers": [
      { "connectionId": "acme-idp", "name": "Acme IdP", "loginUrl": "/oidc/acme-idp/login", "type": "oidc", "iconUrl": null }
    ],
    "autoChallenge": null,
    "turnstileSiteKey": null
  },
  "organization": { "id": "org_123", "slug": "widgets-inc", "name": "Widgets Inc" }
}
```

`organization` is `null` (or the member is absent) when the request resolved to no organisation:
a single-tenant deployment, or one with no custom-domain pin for this host. The library resolves the organisation for an anonymous, pre-authentication request itself, in the order set out in [Organizations](organizations#organizations-on-the-login-page): an authoritative host pin first, then the authorize request's organisation, then a single-entry client restriction. A host with its own pre-auth resolution (Authagonal Cloud pins one per custom domain) sets that pin through `ITenantContext` (`OrganizationId` with `OrganizationIdIsAuthoritative`), which `LoginBootPayloadBuilder.BuildAsync` resolves through `PreAuthOrganizationResolver`, or builds a `LoginBootPayload` record itself and passes it to `LoginBootPayloadBuilder.InjectIntoShell`. `BuildAsync` takes no organization argument.

When `organization.name` is present and differs from `branding.appName`, read after any [branding set](#branding-sets) and organisation branding are merged (case-insensitive, trimmed,
so an organisation named the same as the tenant does not produce "Acme / Signing in to Acme"),
the login card renders a subtitle under the heading: "Signing in to {name}"
(`data-testid="login-org-name"`, i18n key `login.signingInTo`). It is rendered once, by the shared
`AuthLayout` header, so every route that mounts through it (sign in, register, forgot/reset
password, the MFA challenge and setup pages, the device page, consent and agent-consent, grants,
and account) shows it identically. Nothing renders, and the header keeps its normal spacing, when
`organization` is absent, `null`, or its name matches `branding.appName`.

## Organisation Branding

When the request resolves to an organisation, that organisation's `BrandingJson` is merged field by field over the branding beneath it: the tenant's, with the client's [branding set](#branding-sets) over it when the page has one. The result is the `branding` member of the boot payload. A null or absent field inherits the value beneath, unknown keys are ignored, a value of the wrong kind keeps the value beneath for that key, `languages` replaces the list beneath, and a malformed document changes nothing. An organisation cannot set `showRegistration`. The rules are in [Organizations](organizations#organization-branding) (`OrganizationBranding.Merge`).

The standalone server builds the boot payload with `LoginBootPayloadBuilder` for the login routes (`/login`, `/accept-invite` and the other SPA routes; the bare `/` is served as the plain `index.html` with no payload, so it shows no organization), and `MapAuthagonalLoginFallback()` inlines it as `<script type="application/json" id="authagonal-boot">` just before `</head>`. `branding.json` is re-read on every request, so an edit to the mounted file applies at once; an absent or malformed file is treated as `{}` (with a warning for a malformed one). If anything fails, the plain `index.html` is served and the SPA fetches `/branding.json` as before.

## Organisation Branding in Invitation Emails

`Organization.BrandingJson` is a JSON object the host owns. Besides the login page ([above](#organisation-branding)), the library reads it in the invitation email (`IEmailService.SendUserInviteEmailAsync`, see [Organizations](organizations#inviting-people)). For an invite into an organization, the built-in sender takes `appName`, `logoUrl` and `primaryColor` from it, field by field, over the email's own defaults: `Authagonal`, no logo and `#2563eb` (the login app's defaults). A field that is missing, empty or not a string is unset; a logo must be an absolute `https` URL and a colour a simple CSS colour (hex, `rgb()`/`hsl()` or a keyword), otherwise it is unset too. Malformed JSON is ignored: an invitation is never refused for an organization's branding.

The subject is the localized invite title and the app name, the body names the organization, and every value is HTML-encoded. A plain invite (no organization) uses the defaults and names the sender (`Email:SenderName`, else `Authagonal`).

A host with its own `IEmailService` is unaffected. The interface's default `SendUserInviteEmailAsync` sends the password-reset email with the accept link; override it to send an invitation that wears your own branding. The page the link opens, `/accept-invite`, is part of the login app and takes the tenant's `branding.json`, with the organization named by its `organization` parameter merged over it ([above](#organisation-branding)). The built-in link names no client, so the page has no [branding set](#branding-sets).

## Branding Sets

A branding set is a named set of login-page branding. A host defines the sets it needs, and each OAuth client names at most one. Many clients can share a set. A person signing in to a client that names a set sees the login pages in it.

No page looks different until a set exists and a client names it. A set changes no email.

### Define a set and name it

A set has a name and a branding document in `branding.json`'s own shape. Define sets in [configuration](configuration#branding-sets) or through the [admin API](admin-api#branding-sets). A client names its set in `BrandingSet` (configuration) or `brandingSet` (admin API):

```json
{
  "BrandingSets": [
    { "Name": "reader", "Branding": { "appName": "Reader", "primaryColor": "#0f766e" } },
    { "Name": "planner", "Branding": { "appName": "Planner", "primaryColor": "#7c3aed" } }
  ],
  "Clients": [
    { "ClientId": "reader-web", "BrandingSet": "reader" },
    { "ClientId": "planner-web", "BrandingSet": "planner" }
  ]
}
```

A name is 1 to 64 ASCII letters, digits, `-`, `_` and `.`, starting with a letter or digit. Names are case-sensitive: `reader` and `Reader` are two sets. Dynamic client registration cannot give a client a set.

### The three layers

A page's branding is built field by field, in this order:

1. the tenant's branding (`branding.json`);
2. then the client's set;
3. then the [organisation's](#organisation-branding).

A later layer wins for each field it sets. A null or absent field inherits. `languages` replaces the whole list.

For example:

| Field | Tenant | Set `reader` | Organisation | The page shows |
|---|---|---|---|---|
| `appName` | `Acme Corp` | `Reader` | | `Reader` |
| `primaryColor` | `#1a56db` | `#0f766e` | | `#0f766e` |
| `logoUrl` | `/branding/acme.svg` | `/branding/reader.svg` | `/branding/widgets.svg` | `/branding/widgets.svg` |
| `supportEmail` | `help@acme.com` | | | `help@acme.com` |

The "Signing in to {organisation}" line follows its [usual rule](#organisation-name), read against the merged `appName`, here `Reader`.

### What a set may set

A set may set every field `branding.json` may, the 19 in [Options](#options):

`appName`, `logoUrl`, `primaryColor`, `supportEmail`, `showForgotPassword`, `showRegistration`, `customCssUrl`, `welcomeTitle`, `welcomeSubtitle`, `languages`, `poweredBy`, `darkMode`, `lightBg`, `lightCardBg`, `darkBg`, `darkCardBg`, `darkPrimaryColor`, `lightLogoBg`, `darkLogoBg`.

That includes `showRegistration`, which an organisation still cannot set. Any other key is kept with the set and has no effect. The email colours are among them.

### How a page finds its client

A login page reads its client from its own address. It uses the first of these that is there:

1. the `client_id` in its `returnUrl`;
2. its own `client_id` parameter (a device's sign-in);
3. its `continue_client` parameter (a link from an email).

The first one there decides. If that client is unknown, disabled or names no set, the page has no set, and the next one is not tried. The organisation is found as it is without sets.

A set is not private: anyone who knows a client id can open a login page that wears its set.

The set reaches the page in the `authagonal-boot` payload. The standalone server sends it on every login route except the bare `/`. A host that serves the login app itself needs that payload, from `LoginBootPayloadBuilder`, to show sets.

### Which pages keep the client

The sign-in's client stays with it on:

- the sign-in, register and forgotten-password pages, and the links between them;
- the MFA challenge and setup pages, and the consent page;
- the password-reset link sent by email. The reset page keeps the sign-in on its links to sign in and to ask again;
- the `/login` addresses a confirm-email link leads to, failed ones included, and the sign-in link on its own small page;
- the return from an external sign-in that has a `returnUrl`, including an OIDC provider's error such as a cancelled sign-in;
- a device's `verification_uri_complete`. It carries `client_id` when the client names a set, and the device page keeps it through sign-in.

These are not branded by the client:

- a device code typed at `verification_uri`. That person has named no client, and looking the code up before sign-in would let anyone test codes;
- a password reset asked for, or an account registered, on a page that has only `continue_client`. The emailed link (to reset the password, or to confirm the address) carries on a `returnUrl`, and that page has none;
- the agent-consent page, unless its `returnUrl` names a client. The id in its path is the agent, not the app;
- `/account` and `/grants` opened by themselves;
- the small server page a confirm-email link opens, which has no branding;
- a host that serves the login app without the boot payload.

### When a set cannot be had

A set never stops a page. The page is served with the tenant's branding, or the organisation's, when:

- the client is unknown or disabled, or names no set;
- the client names a set that does not exist. The log has a warning that names the set;
- a store fails, or has not answered within two seconds. The log has a warning.

A value of the wrong kind inside a set keeps the value beneath it for that field, with a warning that names the set.

The set store, `IBrandingSetStore` (`Authagonal.Core.Stores`), is optional. The Azure, AWS and SQL providers register one, and their client stores keep the set's name. A host with its own provider that wants sets registers that interface, and keeps `OAuthClient.BrandingSet` in its client store. A host whose own provider registers none starts and serves as before: pages have no set, the admin routes answer `501`, and the `BrandingSets` section is ignored with a warning.

### Undo it

- **One client.** Send `"brandingSet": ""` or `null` in a `PUT` to the [client](admin-api#clients). In configuration, set `"BrandingSet": ""`; removing the key keeps the stored value. A `Clients` entry in configuration that names a set puts it back at the next start, so change it there too.
- **One set.** `DELETE /api/v1/branding-sets/{name}`. Clients that name it keep the name and fall back to the tenant's branding. A new set with that name applies to them again. Remove it from the `BrandingSets` section too, or it returns at the next start.

A change through the admin API shows on the next page served, with no restart.

## Configuration

Place a `branding.json` file in the `wwwroot/` directory (or mount it into the Docker container):

```json
{
  "appName": "Acme Corp",
  "logoUrl": "/branding/logo.svg",
  "primaryColor": "#1a56db",
  "darkPrimaryColor": "#3b82f6",
  "darkMode": "auto",
  "supportEmail": "help@acme.com",
  "showForgotPassword": true,
  "customCssUrl": "/branding/custom.css"
}
```

### Options

| Property | Type | Default | Description |
|---|---|---|---|
| `appName` | `string` | `"Authagonal"` | Displayed in the header and browser tab title |
| `logoUrl` | `string \| null` | `null` | URL to a logo image. When set, replaces the text header. |
| `primaryColor` | `string` | `"#2563eb"` | Hex color for buttons, links, and focus indicators |
| `supportEmail` | `string \| null` | `null` | Support contact email (reserved for future use) |
| `showForgotPassword` | `boolean` | `true` | Show/hide the "Forgot password?" link on the login page |
| `showRegistration` | `boolean` | `false` | Show/hide the self-service registration link |
| `customCssUrl` | `string \| null` | `null` | URL to a custom CSS file loaded after the default styles |
| `welcomeTitle` | `LocalizedString` | `null` | Optional greeting rendered under the header on the auth pages (plain string or `{ "en": "...", "de": "..." }`). Nothing is rendered when unset. |
| `welcomeSubtitle` | `LocalizedString` | `null` | Optional line under `welcomeTitle`, same form. Nothing is rendered when unset. |
| `languages` | `array \| null` | `null` | Language selector options (`[{ "code": "en", "label": "English" }, ...]`). `null` shows all shipped languages except novelty locales (see [Localization](localization)). |
| `poweredBy` | `boolean` | `true` | Show/hide the "Powered by Authagonal" footer on the auth pages |
| `darkMode` | `"off" \| "auto" \| "force"` | `"auto"` | Default theme when the visitor hasn't picked one: `"off"` (light only), `"auto"` (follow the OS preference), `"force"` (always dark). The visitor's theme toggle still wins. |
| `lightBg` | `string \| null` | `null` | Page background color in light mode |
| `lightCardBg` | `string \| null` | `null` | Card/form background color in light mode |
| `darkBg` | `string \| null` | `null` | Page background color in dark mode |
| `darkCardBg` | `string \| null` | `null` | Card/form background color in dark mode |
| `darkPrimaryColor` | `string \| null` | `null` | Overrides `primaryColor` in dark mode |
| `lightLogoBg` | `string \| null` | `null` | Logo chip background in light mode (see below) |
| `darkLogoBg` | `string \| null` | `null` | Logo chip background in dark mode (see below) |

Color values must be a hex color (`#rgb`, `#rrggbb`, `#rrggbbaa`) or an `rgb()`/`rgba()`/`hsl()`/`hsla()` expression; anything else is ignored. The per-mode colors are injected as a `<style id="branding-theme-vars">` rule after the bundled styles: the `light*` values at `:root:where(:not(.dark))`, so they never apply in dark mode; the dark values at `.dark`; and `primaryColor` at `:root`, since it is the base color for both modes. `:where()` adds no specificity, so `customCssUrl` still overrides them all.

### Logo Background Chip

If your logo has white or transparent artwork it can disappear against the light card. Set `lightLogoBg` and/or `darkLogoBg` to render the logo inside a padded, rounded "chip" with that background color:

```json
{
  "logoUrl": "/branding/logo.svg",
  "lightLogoBg": "#1c1e22",
  "darkLogoBg": "#1c1e22"
}
```

The chip (a `data-auth="logo-chip"` wrapper driven by the `--auth-logo-bg` CSS variable) only gets its padding and background when a logo background is configured, so tenants that don't set one see the logo flush on the card exactly as before. The two fields are independent: set only `lightLogoBg` to chip the logo in light mode and leave it bare in dark mode.

## Docker Example

Mount your branding files into the container:

```bash
docker run -p 8080:8080 \
  -v ./my-branding/branding.json:/app/wwwroot/branding.json \
  -v ./my-branding/logo.svg:/app/wwwroot/branding/logo.svg \
  -v ./my-branding/custom.css:/app/wwwroot/branding/custom.css \
  -e Storage__ConnectionString="..." \
  -e Issuer="https://auth.example.com" \
  authagonal
```

Or with docker-compose:

```yaml
services:
  authagonal:
    build: .
    ports:
      - "8080:8080"
    volumes:
      - ./my-branding/branding.json:/app/wwwroot/branding.json
      - ./my-branding/assets:/app/wwwroot/branding
    environment:
      - Storage__ConnectionString=...
      - Issuer=https://auth.example.com
```

## Custom CSS

The `customCssUrl` option loads an additional stylesheet after the default styles, so your rules take precedence. Useful for changing fonts, adjusting spacing, or restyling specific elements. The URL must be same-origin (relative URLs like `/branding/custom.css` are fine); cross-origin stylesheets are silently skipped.

### CSS Custom Properties

The login UI exposes several CSS custom properties for fine-grained control:

| Property | Default | Description |
|---|---|---|
| `--brand-primary` | `#2563eb` | Primary color for buttons, links, focus rings |
| `--auth-bg` | `#f3f4f6` | Page background color |
| `--auth-card-bg` | `#ffffff` | Card/form background color |
| `--auth-logo-bg` | `transparent` | Logo chip background (chip padding only appears when a logo bg is configured) |
| `--auth-radius` | `0.5rem` | Border radius for the auth card |
| `--auth-font` | *(inherit; system font stack)* | Font family for the auth card |
| `--auth-heading` | `#111827` | Heading text color |

The color variables here map directly to config fields (`primaryColor`, `lightBg`/`darkBg`, `lightCardBg`/`darkCardBg`, `lightLogoBg`/`darkLogoBg`), so prefer the config for simple color changes and reserve custom CSS for everything else.

Override them in your custom CSS:

```css
:root {
  --brand-primary: #059669;
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

The login UI uses Tailwind CSS. Custom CSS can target standard HTML elements and Tailwind utility classes. The exported UI components (`Button`, `Input`, `Card`, `Alert`, etc.) use Tailwind internally.

## Dark Mode

The login SPA ships with light, dark, and **system** themes. The theme toggle is always visible in the layout. User selection is persisted to `localStorage` under the `auth-theme` key.

### How It Works

- **Default**: until the visitor picks a theme, the `darkMode` branding option sets the default: `"off"` (light), `"auto"` (system, the default), or `"force"` (dark). Once the visitor uses the toggle, their choice always wins.
- **Detection**: when the theme is "system", the SPA observes `window.matchMedia('(prefers-color-scheme: dark)')` and re-applies the theme automatically as the OS preference changes.
- **Application**: the SPA toggles a `.dark` class on `<html>`. Tailwind's dark variant (`&:where(.dark, .dark *)`) activates the dark styles compiled into every component.
- **Persistence**: explicit "light" / "dark" / "system" choices are stored in `localStorage`.

### CSS Variables

Light values are declared at `:root`; dark-mode overrides are scoped to `.dark`, so tenant branding in `customCssUrl` always takes precedence when supplied.

| Variable | Light | Dark |
|---|---|---|
| `--auth-bg` | `#f3f4f6` (or `lightBg`) | `#030712` (or `darkBg`) |
| `--auth-card-bg` | `#ffffff` (or `lightCardBg`) | `#111827` (or `darkCardBg`) |
| `--auth-heading` | `#111827` | `#f9fafb` |
| `--auth-logo-bg` | `transparent` (or `lightLogoBg`) | `transparent` (or `darkLogoBg`) |
| `--brand-primary` | `#2563eb` (or `primaryColor`) | the light value (or `darkPrimaryColor`) |

### Disabling or Overriding

Tenant branding always wins. To force a single theme, set your own values in `customCssUrl`:

```css
/* Force dark palette regardless of user choice */
:root {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
.dark {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

To remove the theme toggle entirely, use the npm package path, import `AuthLayout` and render without the toggle, or fork the SPA.

### Data Attributes

All login form elements have `data-auth` attributes for CSS targeting and test automation:

| Attribute | Element |
|---|---|
| `data-auth="page"` | Main page wrapper |
| `data-auth="header"` | Header section |
| `data-auth="logo-chip"` | Wrapper around the logo image (padded only when a logo background is set) |
| `data-auth="logo"` | Logo image |
| `data-auth="app-name"` | App name heading |
| `data-auth="welcome-title"` / `data-auth="welcome-subtitle"` | The optional `welcomeTitle` / `welcomeSubtitle` lines (only present when set) |
| `data-auth="content"` | Main content area |
| `data-auth="languages"` | Language selector |
| `data-auth="language-trigger"` | Language selector trigger button |
| `data-auth="theme-toggle"` | Light/system/dark theme toggle |
| `data-auth="powered-by"` | "Powered by Authagonal" footer |
| `data-auth="login-form"`, `"email-field"`, `"password-field"`, `"submit-button"` | The sign-in form and its parts (login page only) |

Target these in your custom CSS:

```css
[data-auth="header"] {
  background: linear-gradient(135deg, #667eea, #764ba2);
}
```

### Example: Custom Background and Font

```css
/* custom.css */
body {
  font-family: 'Inter', sans-serif;
  background-color: #0f172a;
}
```

## Customization Tiers

| Level | What You Do | Update Path |
|---|---|---|
| **Config only** | Mount `branding.json` + logo | Seamless, update the Docker image, keep your mounts |
| **Config + CSS** | Add `customCssUrl` with style overrides | Same, CSS classes are stable |
| **npm package** | `npm install @authagonal/login`, customize `branding.json`, build into `wwwroot/` | Updatable, `npm update` pulls new versions |
| **Fork the SPA** | Clone `login-app/`, modify source, build your own | You own the UI, server updates are independent |
| **Write your own** | Build a completely custom frontend against the auth API | Full control, see [Auth API](auth-api) for the contract |

See `demos/custom-server/` for a working example with custom branding (green theme, "Acme Corp").

---
layout: default
title: Backend-for-Frontend (BFF)
locale: de
---

# Backend-for-Frontend (BFF)

Eine Browser-SPA, die ein Access oder Refresh Token in einem für JavaScript erreichbaren Speicher hält, setzt beide einem XSS-Angriff aus. Das BFF ist ein **vertraulicher OIDC-Client, den Sie in Ihrem eigenen Backend betreiben**. Es führt den Authorization-Code-Ablauf mit PKCE serverseitig aus, hält die Tokens in einer serverseitigen Sitzung und gibt dem Browser nichts außer einem httpOnly-Sitzungscookie. Aufrufe der SPA an Ihre APIs laufen über den Proxy des BFF, der beim Weiterleiten das Access Token der Sitzung anhängt.

Es wird zweimal ausgeliefert, mit demselben Protokoll:

| Paket | Für | Quelle |
|---|---|---|
| `Authagonal.Bff` (NuGet) | ASP.NET-Core-Hosts | `src/Authagonal.Bff/` |
| `@authagonal/bff` (npm) | Express und Next.js (App Router) | `bff-lib/` |

Das BFF ist ein gewöhnlicher vertraulicher Client des Auth-Hosts: Es nutzt die OIDC-Discovery sowie die Endpunkte für Authorize, Token, Revocation und End Sitzung. Vom Auth-Host braucht es also nur einen registrierten Client.

## 1. Einen BFF-Client registrieren
{: id="1-register-a-bff-client"}

Der Client muss **vertraulich** sein (er hat ein Secret), PKCE verlangen und `offline_access` erlauben, wenn Sie serverseitige Erneuerung wünschen. Registrieren Sie:

- die Redirect-URI `https://app.example.com/bff/callback`
- die Post-Logout-Redirect-URI `https://app.example.com/` (und `https://app.example.com/bff/logout-callback`, wenn Sie beim Logout `returnUrl` verwenden, siehe [Logout](#logout))

Für ein subjektweites "überall abmelden" per [Back-Channel Logout](index#key-features) registrieren Sie den Client mit `BackChannelLogoutSessionRequired = false`. Das BFF akzeptiert Logout Tokens, die `sid` oder nur `sub` tragen.

## 2. Einbinden (.NET)
{: id="2-wire-it-up-net"}

```csharp
builder.Services.AddAuthagonalBff(o =>
{
    o.Authority    = "https://auth.example.com";
    o.ClientId     = builder.Configuration["Bff:ClientId"]!;
    o.ClientSecret = builder.Configuration["Bff:ClientSecret"]!;
    o.Scope        = ["openid", "profile", "email", "offline_access"];
    o.PostLogoutRedirectUri = "https://app.example.com/";
});

var app = builder.Build();
app.UseForwardedHeaders();   // required behind a reverse proxy or ingress
app.MapAuthagonalBff();
app.MapFallbackToFile("index.html");
app.Run();
```

`UseForwardedHeaders` ist wichtig: Hinter einem Proxy, der TLS terminiert, sieht das BFF einfaches http. Ohne diesen Aufruf wird das `__Host-`-Sitzungscookie ohne `Secure` geschrieben, und Browser verwerfen es. Wie Sie den Proxy deklarieren, beschreibt [Installation](installation#production-security-checklist).

### Node (Express) {#node-express}

```ts
import { authagonalBff } from '@authagonal/bff/express';

app.set('trust proxy', 1);
app.use(authagonalBff({
  authority: 'https://auth.example.com',
  clientId: process.env.BFF_CLIENT_ID!,
  clientSecret: process.env.BFF_CLIENT_SECRET!,
  scope: ['openid', 'profile', 'email', 'offline_access'],
  cookieSecret: process.env.BFF_COOKIE_SECRET!,   // encrypts the session cookie
  postLogoutRedirectUri: 'https://app.example.com/',
}));
```

Für Next.js verwenden Sie `createBffRoute` aus `@authagonal/bff/next` in `app/bff/[...bff]/route.ts`. Beides ist in `bff-lib/README.md` beschrieben.

## Endpunkte {#endpoints}

Eingehängt unter `BasePath` (Standard `/bff`).

| Route | Zweck |
|---|---|
| `GET /bff/login?returnUrl=/` | Startet den Login: setzt ein Korrelations-Cookie pro Login und leitet mit PKCE (`S256`), `state` und `nonce` an `/connect/authorize` weiter. |
| `GET /bff/callback` | Die OIDC-Redirect-URI (`CallbackPath`). Tauscht den Code ein und legt die Sitzung an. |
| `GET /bff/user` | `{ isAuthenticated, claims, sessionExpiresAt }`. Erfordert den Anti-Forgery-Header. Immer `Cache-Control: no-store`. |
| `GET\|POST /bff/logout` | Beendet die Sitzung lokal und beim Auth-Host. Ein `POST` erfordert den Anti-Forgery-Header; ein `GET` ist eine einfache Navigation. |
| `GET /bff/logout-callback` | Zielseite für den End-Session-Roundtrip, wenn dem Logout eine `returnUrl` übergeben wurde. |
| `POST /bff/backchannel-logout` | Empfänger des OIDC-Back-Channel-Logouts von Server zu Server. Authentifiziert durch das signierte Logout Token, daher ohne CSRF-Header. |
| `GET /bff/ws-ticket` | Optional (`WsTicketsEnabled`), nur .NET. Siehe [WebSocket-Authentifizierung](websocket-auth). |
| `GET /bff/token?resource=...` | Optional (`TokenEndpointEnabled`), nur .NET. Siehe [Ausgetauschte Tokens für einen anderen Origin](#exchanged-tokens-for-another-origin). |
| `ANY /bff/api/**` | Der Proxy, der Tokens einfügt. Wird nur eingehängt, wenn `Upstreams` nicht leer ist. |

`claims` in `/bff/user` ist eine flache String-Map der Claims des id_token, ohne die Protokollbestandteile (`iss`, `aud`, `exp`, `iat`, `nbf`, `nonce`, `at_hash`, `c_hash`, `s_hash`, `azp`, `jti`, `sid`, `auth_time`, `acr`, `amr`, `typ`). Array-Claims wie `roles` und `groups` werden durch Leerzeichen verbunden. Die Claims werden aus jedem erneuerten id_token neu gelesen; eine nach dem Login vergebene Rolle erreicht die SPA also bei der nächsten Erneuerung und nicht erst beim nächsten Login.

## Aus dem Browser {#from-the-browser}

Jeder Aufruf, der keine Navigation ist, trägt einen statischen Header, der zusammen mit `SameSite=Lax` vor CSRF schützt. Jeder Wert wird akzeptiert; geprüft wird nur, ob der Header vorhanden ist.

```js
const me = await fetch('/bff/user', { headers: { 'X-Authagonal-Bff': '1' } }).then(r => r.json());
if (!me.isAuthenticated) location.href = '/bff/login?returnUrl=' + encodeURIComponent(location.pathname);
```

An- und abgemeldet wird per **Navigation** (`location.href = '/bff/login'`), nicht per `fetch`. Der Name des Headers steht in `AntiForgeryHeader`.

## Der Proxy {#the-proxy}

Konfigurieren Sie Upstreams; die SPA ruft dann `/bff/api/<prefix>/...` auf:

```csharp
o.Upstreams.Add(new BffUpstream
{
    Prefix = "/orders",
    TargetBaseUrl = "https://api.internal.example.com",
});
```

Der Proxy verlangt den Anti-Forgery-Header und eine aktive Sitzung, erneuert das Access Token, wenn es innerhalb von `RefreshThresholdSeconds` abläuft, leitet den Request mit `Authorization: Bearer` weiter und streamt die Antwort zurück. Das Sitzungscookie wird nie weitergeleitet. Eingehende Header `X-Forwarded-*`, `Forwarded` und `X-Real-IP` werden entfernt und aus dem eigenen Zustand des BFF neu gesetzt, sodass ein Skript in der SPA keine Client-IP und kein Schema vorgeben kann. Weiterleitungen des Upstreams werden an den Browser durchgereicht, statt ihnen zu folgen.

Pro Upstream (`BffUpstream`):

| Eigenschaft | Bedeutung |
|---|---|
| `Prefix` | Pfad nach `/bff/api`, der diesen Upstream auswählt. |
| `TargetBaseUrl` | Wohin passende Requests weitergeleitet werden. |
| `StripPrefix` | Entfernt das passende Präfix, bevor der Pfad an das Ziel angehängt wird. So kann ein BFF auf mehrere Backends verteilen, die sich einen Pfad-Namensraum teilen. |
| `RequiredAuthority` | Paare der Form `"type:action"`. Der Proxy prüft die `authorization_details` nach RFC 9396 im ausgehenden Token und gibt 403 zurück, sofern nicht jedes Paar erlaubt ist. Siehe [Agentic Auth](agentic-auth). |
| `AuthorityLocation` | Die `locations`-Wurzel, unter der dieser Upstream bekannt ist, wenn sie von `TargetBaseUrl` abweicht. |
| `StrictAuthority` | Lehnt den Aufruf ab, wenn ein Grant eine Einschränkung trägt, die der Proxy nicht auswerten kann, statt ihn durchzureichen. |

Verwandte Optionen: `AllowAnonymousProxyRequests` leitet einen Request ohne Sitzung (oder mit einer, deren Erneuerung abgelehnt wurde) ohne `Authorization`-Header weiter, statt mit 401 zu antworten; gedacht für APIs, die selbst entscheiden. Eine durch `RequiredAuthority` geschützte Route ist nie anonym. `ExchangeRoutes` bindet Proxy-Routen an einen [Austausch nach RFC 8693](agentic-auth), sodass der Upstream statt des primären Tokens der Sitzung ein eingeschränktes, kontextgebundenes Token erhält: Jede Route hat ein `PathPattern` mit genau einem Platzhalter (die einzige unterstützte Einschränkung ist `:guid`), das erfasste Segment wird als Austauschparameter gesendet, und ein abgelehnter Austausch ergibt eine 403 (einer, der [nicht abgeschlossen werden konnte](#exchange-failures), ergibt eine 503). Eine unbekannte Einschränkung führt schon beim Start zu einem Fehler, statt stillschweigend das weiter reichende Token weiterzuleiten.

## Wenn der Identity Provider nicht verfügbar ist {#when-the-identity-provider-is-unavailable}

Eine Sitzung endet bei der Erneuerung nur, wenn der Token-Endpunkt mit einer 4xx antwortet, deren OAuth-`error` `invalid_grant` ist ([RFC 6749 §5.2](https://www.rfc-editor.org/rfc/rfc6749#section-5.2)). Alles andere (eine 5xx, 408, 429 oder sonstige 4xx, `invalid_client` und `unauthorized_client` eingeschlossen, ein Netzwerk-, DNS- oder TLS-Fehler, eine Zeitüberschreitung, ein Body, der kein JSON ist) erhält die Sitzung, und eine Ablehnung, die einen `error` nennt, wird mit diesem Code als Warnung protokolliert. Dass die Sitzungen eines deaktivierten Clients auf diese Weise angemeldet bleiben, obwohl er keine neuen Anmeldungen erhält, ist beabsichtigt. Die Erneuerung beginnt `RefreshThresholdSeconds` vor dem Ablauf, sodass das aktuelle Access Token weiter verwendet wird, bis es tatsächlich abläuft. Danach gilt:

| Pfad | Antwort |
| --- | --- |
| `/bff/user` | 200, `isAuthenticated: true`, die in der Sitzung gehaltenen Claims. Auf diesem Weg verlässt kein Token das BFF. |
| `/bff/api/**` | 503 mit `Retry-After`, auch mit `AllowAnonymousProxyRequests`. Das abgelaufene Token wird nie weitergeleitet. |
| `/bff/ws-ticket`, `/bff/token` (.NET) | 503 mit `Retry-After`. |
| `/bff/logout` | Meldet wie üblich ab: Die Sitzung wird entfernt und das Cookie gelöscht. Der Widerruf wird zweimal versucht, und die Abmeldung wartet höchstens 2 Sekunden darauf. Kann der `end_session_endpoint` nicht ermittelt werden, entspricht die Antwort der für einen Provider, der keinen hat, sodass die Sitzung beim Provider selbst bestehen bleibt. |

Abgesehen vom Logout bleibt das Sitzungscookie in jedem Fall unangetastet, und die eigene Lebensdauerobergrenze der Sitzung gilt weiterhin: Eine abgelaufene Sitzung wird abgemeldet, ob der Provider verfügbar ist oder nicht. Nach einem Fehlschlag versucht ein Prozess dieselbe Sitzung 5 Sekunden lang nicht erneut, oder, wenn eine 429 oder 503 `Retry-After` trägt, bis zu diesem Zeitpunkt, höchstens 60 Sekunden. Eine 503, die weniger als 5 Sekunden nennt, wird befolgt, bis hinunter zu 1 Sekunde, sodass ein Wiederholungsversuch, der noch im Wiederverwendungs-Kulanzfenster des Servers liegt, nicht darüber hinaus zurückgehalten wird; eine 429, die weniger nennt, wartet trotzdem 5.

Ein zwischengespeichertes Discovery-Dokument bleibt in Gebrauch, wenn sein erneutes Abrufen fehlschlägt oder ein Dokument liefert, das die Issuer- und https-Prüfungen nicht besteht. Nach einem fehlgeschlagenen Abruf wartet der nächste Versuch 5 Sekunden. Nach einem abgelehnten Dokument wartet Node ebenfalls 5 Sekunden; .NET fragt sofort erneut an und dann höchstens alle 5 Minuten, bis ein Dokument die Prüfung besteht. Ein Fall ist in .NET anders: Ein erneut abgerufenes Dokument mit einer `http`-`jwks_uri` unter einer `https`-Authority zählt als fehlgeschlagener Abruf, nicht als abgelehntes Dokument. Ein `revocation_endpoint` ohne `https` unter einer `https`-Authority führt nicht zur Ablehnung des Dokuments: Nur dieser Endpunkt wird ignoriert, mit einer Warnung, die ihn nennt, und der Logout widerruft dann nichts beim Provider.

Ein eigener `ITokenClient` entscheidet, auf welche Seite ein Fehlschlag fällt: Werfen Sie `BffTokenException(message, statusCode, error)`. Der Konstruktor, der nur eine Meldung nimmt, wird als abgelehnter Grant gelesen und beendet die Sitzung. Ein Node-Host, der `RefreshCoordinator.ensureFresh` selbst aufruft, muss `BffRefreshUnavailableError` behandeln.

## Wenn eine Erneuerung unterbrochen wird {#when-a-refresh-is-interrupted}

Ein Refresh Token wird rotiert: Es einzulösen verbraucht es. Hat das BFF also eines gesendet, wird das Ergebnis bis in den Sitzungsspeicher durchgeführt:

- Die Erneuerung stoppt nicht, wenn die Anfrage, die sie ausgelöst hat, abgebrochen wird.
- Anfragen warten 10 Sekunden auf den Token-Aufruf. Danach erhalten sie das aktuelle Access Token, solange es noch gültig ist, andernfalls eine 503 mit `Retry-After`, und der Aufruf läuft ohne sie weiter: Seine Antwort wird wie eine prompte gespeichert, und die Instanz startet währenddessen keine zweite Einlösung für die Sitzung.
- Der Token-Aufruf selbst wird nach 60 Sekunden aufgegeben, auch wenn der `HttpClient` länger zulässt (ein kürzerer `HttpClient`- oder `fetch`-Timeout gilt weiterhin). Ein eigenes `ITokenClient.RefreshAsync` sollte sein Cancellation Token beachten: Ein Ergebnis, das nach den 60 Sekunden eintrifft, wird verworfen.
- Das Stoppen des Prozesses kann weiterhin eine Erneuerung verlieren. Ein .NET-Host, der stoppt, lässt die noch wartenden Anfragen auslaufen, wartet aber nicht auf einen Token-Aufruf, dessen Anfragen alle beantwortet wurden. In Node verliert ein Prozess, der sich beendet, den Aufruf; `server.close()` ohne `process.exit` lässt ihn abschließen. Auf einem Host, der eine Funktion anhält oder stoppt, sobald ihre Antwort gesendet ist (serverloses Hosting des Next.js-Adapters), wird ein Token-Aufruf, der seine Anfragen überlebt, womöglich nicht abgeschlossen oder nicht gespeichert. Nach einer verlorenen Erneuerung legt die nächste ein verbrauchtes Token vor.
- Ein fehlgeschlagener Schreibvorgang der Sitzung wird wiederholt. Schlägt er weiterhin fehl, werden die neuen Tokens im Arbeitsspeicher gehalten (höchstens 1000 Sitzungen, höchstens 10 Minuten) und von einer späteren Anfrage geschrieben, die dieselbe Instanz erreicht. Eine andere Instanz kann sie nicht sehen, und eine Instanz, die stoppt, verliert sie; in beiden Fällen legt die nächste Erneuerung ein verbrauchtes Token vor.
- Eine Sitzung, die über `/bff/logout` auf derselben Instanz abgemeldet wurde, während ihre Erneuerung lief, wird nicht zurückgeschrieben. Andere Entfernungen werden unten behandelt.

`IBffSessionStore.SetAsync` legt sowohl an als auch ersetzt, daher liest das BFF die Sitzung unmittelbar vor dem Schreiben. Zwischen diesen beiden Aufrufen kann eine von einer anderen Instanz vorgenommene Entfernung weiterhin überschrieben werden. Eine Sperre über Replikate hinweg macht das für `/bff/logout` weniger wahrscheinlich, schließt es aber nicht aus: Die Abmeldung wartet 5 Sekunden auf die Sperre und entfernt die Sitzung dann trotzdem, sodass ein in diesem Moment laufender Schreibvorgang der Sitzung diese zurückbringen kann, ebenso einer, der länger als 3 Sekunden stockt und erst nach Freigabe der Sperre ankommt. Der Back-Channel Logout nimmt die Sperre nicht, sodass seine Entfernung von jeder Instanz überschrieben werden kann; die Kill-Marker des .NET-Standardspeichers decken das ab. Nur ein Speicher, der einen Schreibvorgang für eine entfernte Sitzung ablehnt, schließt all das aus; einer, der das Cancellation Token beachtet (.NET) oder einen Schreibvorgang selbst innerhalb von 3 Sekunden abbricht, macht es weniger wahrscheinlich.

## Logout {#logout}

`/bff/logout` widerruft das Refresh Token der Sitzung (nach bestem Bemühen), entfernt die Sitzung, löscht das Cookie und leitet mit dem `id_token_hint` der Sitzung an den End-Session-Endpunkt des Auth-Hosts weiter. Ohne Sitzung gibt es beim Auth-Host nichts zu beenden, daher wird direkt an `PostLogoutRedirectUri` weitergeleitet. Mit einer `returnUrl` leitet der Auth-Host zurück an `/bff/logout-callback`, das das Ziel erneut gegen `ReturnUrlAllowlist` prüft und dorthin weiterleitet. Registrieren Sie diesen Callback als Post-Logout-Redirect-URI des Clients. Ein Widerruf, den der Auth-Host mit 5xx oder 429 oder gar nicht beantwortet, wird einmal wiederholt; schlägt auch das fehl, wird eine Warnung ohne das Token protokolliert. Der zweite Versuch folgt 500 ms nach dem ersten oder nach dem `Retry-After` eines 429 oder 503, wo dieses länger ist; verlangt `Retry-After` länger, als von den unten genannten 2 Sekunden übrig ist, gibt es keinen zweiten Versuch, und die Warnung wird sofort protokolliert. Jede andere Ablehnung (etwa ein 400 oder 401 wegen eines falschen Client-Secrets) wird nicht erneut gesendet: Eine Warnung mit dem Statuscode wird protokolliert, und das Token wird nicht widerrufen. Die Abmeldung wartet höchstens 2 Sekunden auf den Widerruf; ein dann noch offener zweiter Versuch läuft nach der Antwort weiter.

Der Back-Channel Logout entfernt Sitzungen serverseitig: anhand von `sid`, wenn das Logout Token eines enthält, andernfalls jede Sitzung des `sub`. Das Entfernen ist auf den Mandanten beschränkt, dessen Issuer das Token signiert hat, weil `sub` nur innerhalb eines Issuers eindeutig ist. Das Logout Token muss `iat` tragen und aktuell sein.

## Optionsreferenz (.NET) {#options-reference-net}

| Option | Standard | Hinweise |
|---|---|---|
| `Authority`, `ClientId`, `ClientSecret` | Pflicht | Nicht erforderlich, wenn `TenantQueryParam` gesetzt ist. |
| `Scope` | `openid profile offline_access` | `offline_access` ermöglicht die Erneuerung. |
| `BasePath` | `/bff` | |
| `CallbackPath` | `/bff/callback` | Muss der registrierten Redirect-URI entsprechen. |
| `CookieName` | `__Host-agbff` | Das Präfix `__Host-` erzwingt Secure, `Path=/` und keine Domain und erfordert daher https. Für lokale Entwicklung über http überschreiben. |
| `SessionLifetime` | 8 Stunden | Absolute Obergrenze, unabhängig von Erneuerungen. |
| `PersistentCookie` | `false` | Bei true erhält das Cookie ein `Max-Age`, das durch `SessionLifetime` begrenzt ist, und übersteht einen Neustart des Browsers ("angemeldet bleiben"). Der Back-Channel Logout beendet die Sitzung trotzdem. |
| `CorrelationLifetime` | 30 Minuten | Wie lange ein Login zwischen `/bff/login` und dem Callback dauern darf. Deckt Registrierung, Bestätigungs-E-Mail und Anmeldung ab. |
| `RefreshThresholdSeconds` | 60 | |
| `ReturnUrlAllowlist` | leer | Origins, auf die eine nicht relative `returnUrl` zeigen darf. Relative Pfade sind immer erlaubt; alles andere wird zu `/`. |
| `LoginPassthroughParams` | leer | Namen von Query-Parametern, die von `/bff/login` an `/connect/authorize` übernommen werden (zum Beispiel `idp_hint`). Die Standardparameter haben immer Vorrang. |
| `AntiForgeryHeader` | `X-Authagonal-Bff` | |
| `PostLogoutRedirectUri` | keiner | |
| `WsTicketsEnabled`, `WsTicketLifetime`, `TicketExchangeParams` | aus, 30 s, leer | Siehe [WebSocket-Authentifizierung](websocket-auth). |
| `TokenEndpointEnabled`, `TokenEndpointResources`, `TokenEndpointExchangeParams` | aus, leer, leer | Aktivieren ohne Ressourcen führt beim Start zu einem Fehler. |
| `Upstreams`, `ExchangeRoutes`, `AllowAnonymousProxyRequests` | leer, leer, `false` | Siehe [Der Proxy](#the-proxy). |
| `TenantQueryParam` | keiner | Mandantenfähiger Modus, siehe unten. |

Von `SessionMode` ist nur `Store` implementiert; `Stateless` ist reserviert und führt beim Start zu einem Fehler.

Das Node-Paket nimmt die camelCase-Entsprechungen von `authority`, `clientId`, `clientSecret`, `scope`, `basePath`, `callbackPath`, `cookieName`, `refreshThresholdSeconds`, `returnUrlAllowlist`, `postLogoutRedirectUri`, `antiForgeryHeader`, `sessionLifetimeSeconds`, `upstreams` und `tenantQueryParam` entgegen, dazu `cookieSecret`, `sessionStore`, `cookieProtector`, `tenantResolver` und `clientIp`. Die Endpunkte für WebSocket-Tickets und Tokens hat es nicht.

## Sitzungen und der Betrieb mehrerer Instanzen {#sessions-and-running-more-than-one-instance}

Sitzungen werden über `IBffSessionStore` gespeichert. Standard ist `IDistributedCache`, der im Arbeitsspeicher liegt, sofern Sie nicht **vor** `AddAuthagonalBff` einen echten Cache (zum Beispiel Redis) registrieren.

Ein gemeinsamer Cache allein reicht nicht. Die Absicherung, dass nur ein Erneuerungsvorgang gleichzeitig läuft, gilt pro Prozess, während die Sitzung und ihr rotierendes Refresh Token im gemeinsamen Cache liegen. Zwei Replikate können dieselbe Sitzung lesen, beide feststellen, dass sie erneuert werden muss, und beide dasselbe Refresh Token einlösen. Der Auth-Host wertet die zweite Einlösung als Replay eines gestohlenen Tokens und widerruft die gesamte Grant-Familie, wodurch der Benutzer überall abgemeldet wird. Stellen Sie auf einem von zwei Wegen eine Sperre über Replikate hinweg bereit:

- **Registrieren Sie einen `ILeaseProvider`** (beliebiges Backend). Die Provider für Azure, AWS und SQL liefern einen über `AddAuthagonalClustering` mit. Siehe [Skalierung](scaling).
- **Implementieren Sie `IBffRefreshLockStore` in Ihrem Sitzungsspeicher** (`TryAcquireRefreshLockAsync(sessionId, ttl)` und `ReleaseRefreshLockAsync`). Das ist ein bedingter Schreibvorgang mit TTL, zum Beispiel `SET NX PX` bei Redis. Der Standardspeicher kann das nicht anbieten, weil `IDistributedCache` kein Setzen-falls-nicht-vorhanden kennt. Der Node-Sitzungsspeicher bietet die Entsprechungen `acquireRefreshLock` / `releaseRefreshLock`.

Die Sperre wird während der gesamten Erneuerung gehalten. Ein `ILeaseProvider`-Lease wird für 30 Sekunden genommen und alle 10 erneuert. `IBffRefreshLockStore` und die Node-Sperre lassen sich nicht verlängern, sie werden daher für 90 Sekunden angefordert (30 für einen Logout). Eine zurückgelassene Sperre, durch eine Instanz, die stirbt, während sie sie hält, oder durch eine fehlgeschlagene Freigabe, verzögert die nächste Erneuerung dieser Sitzung um bis zu 30 Sekunden bei einem Lease und um 90 bei den anderen beiden, auf einer Instanz, deren Freigabe fehlgeschlagen ist, ebenso wie auf den anderen; Anfragen erhalten währenddessen das aktuelle Access Token oder, sobald es abgelaufen ist, eine 503. Eine Instanz, die neue Tokens hält, die sie nicht schreiben konnte, liefert diese weiter aus, solange ihr Access Token gültig ist, ohne auf die Sperre zu warten. Eine Sperre, die einer bereits aufgegebenen Anfrage gewährt wird, wird freigegeben, sobald die Antwort eintrifft.

Fehlt beides, verlässt sich die Bereitstellung auf `Auth:RefreshTokenReuseGraceSeconds` des Auth-Hosts, das im Server-Host standardmäßig 0 ist (strikt). Das BFF protokolliert beim Start eine Warnung, wenn der Sitzungsspeicher geteilt aussieht und keine Sperre vorhanden ist.

Ein `ILeaseProvider`-Lease wird nach dem Mandanten und dem SHA-256 der Sitzungs-ID benannt (`bff-refresh:<tenant>:<sha256>`); frühere Versionen verwendeten die Sitzungs-ID selbst. Während eines rollierenden Upgrades nehmen alte und neue Instanzen deshalb verschiedene Leases und schließen einander nicht aus. Erneuert je eine davon gleichzeitig dieselbe Sitzung, lösen beide dasselbe Refresh Token ein. Steht `Auth:RefreshTokenReuseGraceSeconds` auf 0 (Standard des Server-Hosts), wertet der Auth-Host die zweite Einlösung als Replay: Er widerruft die Tokens, die er diesem Client für diesen Benutzer ausgestellt hat, und das BFF meldet die Sitzung ab. Ist ein Kulanzfenster gesetzt, erhält die zweite Anfrage die Tokens, die für die erste ausgestellt wurden. Setzen Sie eines für die Dauer des Upgrades, oder stoppen Sie die alten Instanzen, bevor Sie die neuen starten. `IBffRefreshLockStore` und die Node-Sperre sind unverändert. Läuft keine alte Instanz mehr, können die Leases unter den alten Namen gelöscht werden; diese Namen enthalten Sitzungs-IDs.

Ein eigener `IBffSessionStore` muss das Argument `tenantKey` in `RemoveBySidAsync` und `RemoveBySubjectAsync` berücksichtigen. Die weiteren Erweiterungspunkte sind `ICookieProtector` (Standard: ASP.NET Data Protection) und `ITokenClient`.

## Viele Mandanten aus einem BFF {#many-tenants-from-one-bff}

Setzen Sie `TenantQueryParam` (zum Beispiel `"slug"`) und registrieren Sie einen `IBffTenantResolver`. `/bff/login?slug=acme` ermittelt die `BffTenantConfig` des Mandanten (Authority, Client-ID, Secret, Scope), der Schlüssel wird in der Sitzung abgelegt, damit spätere Requests ihn erneut auflösen, und der Back-Channel Logout ermittelt den Mandanten anhand des `iss` im Token über `ResolveByIssuerAsync`. Ist `TenantQueryParam` nicht gesetzt, arbeitet das BFF mit nur einem Mandanten und verwendet die statischen Optionen.

## Ausgetauschte Tokens für einen anderen Origin {#exchanged-tokens-for-another-origin}

Das Cookie-Modell kann keinen Resource Server auf einem anderen Origin erreichen (etwa eine iframe-App, die die SPA einbettet). `TokenEndpointEnabled` fügt `GET /bff/token?resource=<audience>` hinzu, das `{ accessToken, expiresInSeconds }` für ein **ausgetauschtes** Token nach RFC 8693 zurückgibt: adressiert an genau eine Ressource aus `TokenEndpointResources` (alles andere ergibt eine 400 `resource_not_allowed`), gebunden an etwaige Werte aus `TokenEndpointExchangeParams` in der Query und kurzlebig. Der Browser erhält nie das primäre Token der Sitzung und sollte das ausgetauschte nur im Arbeitsspeicher halten. Der Client des Mandanten benötigt den Token-Exchange-Grant und muss die Ressourcen als seine Audiences deklarieren. Ein abgelehnter Austausch ergibt eine 403.

### Fehlgeschlagener Austausch {#exchange-failures}

Dies gilt für die `ExchangeRoutes` des Proxys, `/bff/ws-ticket` und `/bff/token`. Eine 5xx, 408 oder 429 vom Token-Endpunkt, ein Netzwerkfehler, eine Zeitüberschreitung oder ein 2xx-Body, der nicht gelesen werden kann, wird mit 503 und `Retry-After` beantwortet, und die Sitzung bleibt erhalten. Jede andere Antwort (jede sonstige 4xx, gleich welchen `error` sie hat, und die `BffTokenException` eines eigenen `ITokenClient` mit nur einer Meldung) ergibt eine 403, mit Status und Fehlercode auf Warning protokolliert. Keine davon wird zwischengespeichert.

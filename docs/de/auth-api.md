---
layout: default
title: Auth-API
locale: de
---

# Auth-API

Diese Endpunkte treiben die Login-SPA an. Sie verwenden Cookie-Authentifizierung (`SameSite=Lax`, `HttpOnly`).

Wenn Sie eine eigene Login-UI bauen, sind das die Endpunkte, gegen die Sie implementieren müssen.

## Endpunkte {#endpoints}

### Anmelden {#login}

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**Erfolg (200):** Setzt ein Auth-Cookie und liefert:

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

`mfaAvailable` ist `true`, wenn die `MfaPolicy` des Clients `Enabled` ist, der Benutzer MFA aber noch nicht eingerichtet hat (die UI kann die Einrichtung anbieten); in diesem Fall wird zusätzlich ein Feld `clientId` mitgeliefert.

**MFA erforderlich (200):** Hat der Benutzer MFA eingerichtet, wird er **immer** zur MFA aufgefordert, unabhängig von der `MfaPolicy` des anfragenden Clients (MFA ist eine Eigenschaft des Benutzers bzw. der Sitzung, nicht des Clients):

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

Der Client sollte auf eine Seite für die MFA-Abfrage weiterleiten und `POST /api/auth/mfa/verify` aufrufen.

**MFA-Einrichtung erforderlich (200):** Wenn die `MfaPolicy` `Required` ist und der Benutzer keine MFA eingerichtet hat, oder, unter jeder Richtlinie, wenn für das Konto MFA aktiviert ist und es keinen bestätigten Faktor hat:

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

Der Client sollte auf eine Seite zur MFA-Einrichtung weiterleiten. Das Setup-Token authentifiziert den Benutzer über den Header `X-MFA-Setup-Token` gegenüber den Endpunkten zur MFA-Einrichtung. Ein Setup-Token ändert keine Anmeldeverfahren mehr, sobald das Konto einen Faktor hat: Die Setup- und Bestätigungsaufrufe antworten dann mit `403 mfa_required`.

**Fehlerantworten:**

| `error` | Status | Beschreibung |
|---|---|---|
| `invalid_credentials` | 401 | Falsche E-Mail-Adresse oder falsches Passwort. Bei unbekannten E-Mail-Adressen bewusst identisch (Schutz vor Aufzählung). |
| `locked_out` | 423 | Zu viele fehlgeschlagene Versuche. `retryAfter` (Sekunden) ist enthalten. |
| `account_disabled` | 403 | Das Konto ist deaktiviert (wird nur nach einem korrekten Passwort gemeldet) |
| `address_changed` | 403 | Ein Verzeichnis [hat die Adresse des Kontos geändert](scim#a-change-of-address), und niemand hat die neue nachgewiesen (wird nur nach einem korrekten Passwort gemeldet). `message` sagt, dass das Passwort zurückzusetzen ist |
| `email_not_confirmed` | 403 | Die E-Mail-Adresse ist noch nicht verifiziert (wird nur nach einem korrekten Passwort gemeldet) |
| `password_change_required` | 403 | Das Passwort war richtig, doch der Benutzer muss es ändern, bevor er eine Sitzung erhält (wird nur nach einem korrekten Passwort und einem eventuellen MFA-Schritt gemeldet). Der Body enthält `resetToken`, ein einmal verwendbares Token zum Zurücksetzen. Siehe unten. |
| `sso_required` | 409 | Die Domain erfordert SSO. `redirectUrl` verweist auf die SSO-Anmeldung. |
| `sign_in_method_not_allowed` | 403 | Die Organisation des Benutzers erlaubt für diese E-Mail-Adresse keine Passwort-Anmeldung. Die Antwort enthält zusätzlich `allowedMethods` (siehe [Ablehnungen durch Anmelderegeln](#sign-in-rule-refusals)). Wird vor dem Passwort geprüft, daher erhält es auch ein falsches Passwort. |
| `captcha_failed` | 400 | Die Turnstile-Verifizierung ist fehlgeschlagen (nur wenn Turnstile konfiguriert ist; Anfragen benötigen dann ein Feld `turnstileToken`) |
| `email_required` | 400 | Das E-Mail-Feld ist leer |
| `password_required` | 400 | Das Passwortfeld ist leer |

**Passwortänderung erforderlich (403):** Ein Benutzer, der zur Änderung seines Passworts markiert ist (ein Benutzer, der aus einer Duende-Quelle migriert wurde und bei dem das Flag `ChangePassword` gesetzt war, siehe [Migration](migration)), erhält bei einer Passwortanmeldung keine Sitzung. Sobald das Passwort und ein eventueller MFA-Schritt, den der Benutzer hat oder einrichten muss, durchlaufen sind, lautet die Antwort:

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` wird auf dieselbe Weise ausgestellt wie das Token in der E-Mail zum Zurücksetzen eines vergessenen Passworts: Lösen Sie es als `token` bei `POST /api/auth/reset-password` ein. Die Standard-Login-UI leitet den Benutzer auf `/reset-password?p={resetToken}&reason=password_change_required` weiter, wo die Seite zum Zurücksetzen erklärt, warum er dort ist. Ein erfolgreiches Zurücksetzen setzt das neue Passwort und hebt die Anforderung auf; die nächste Anmeldung verläuft ganz normal. Dieselbe Antwort kommt von `POST /api/auth/mfa/verify` (siehe unten) sowie von den Bestätigungen der TOTP- und WebAuthn-Einrichtung, wenn sie eine Passwortanmeldung abschließen. SAML-, OIDC- und Passkey-Anmeldungen werden nicht gesperrt.

### Registrieren {#register}

```
POST /api/auth/register
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Legt ein neues Benutzerkonto an und sendet eine Verifizierungs-E-Mail. Liefert `201 { "success": true, "userId": "..." }`. Optionale Felder: `locale` (BCP-47-Tag, das am Benutzer gespeichert wird) und `customAttributes` (eine String-Map).

Die Registrierung ist bewusst **neutral gegenüber Aufzählung**: Ist die E-Mail-Adresse bereits registriert, ist die Antwort dasselbe neutrale `201` (mit einer Wegwerf-`userId`), und der tatsächliche Inhaber erhält stattdessen per E-Mail einen Hinweis zur Anmeldung bzw. zum Zurücksetzen. Die Registrierung ist außerdem pro IP ratenbegrenzt, bei Überschreitung kommt `429 rate_limited` (Zeitfenster und Obergrenze konfigurierbar über `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes`).

Eine E-Mail-Adresse unter der [Anmelderegel](organizations#sign-in-rules) einer Organisation oder in den `registrationDomains` einer Verbindung wird beantwortet, bevor etwas angelegt wird: `409 sso_required` mit einer `redirectUrl`, die die Adresse als `loginHint` trägt, wenn die Regel das Passwort ausschließt und genau eine externe Methode erlaubt, oder wenn keine Regel die Adresse erfasst und eine Verbindung ihre Domain führt, und das `403` aus [Ablehnungen durch Anmelderegeln](#sign-in-rule-refusals), wenn die Regel das Passwort ausschließt und keine oder mehrere externe Methoden erlaubt. Es hängt allein von der Domain der Adresse ab und verrät daher nichts darüber, ob das Konto existiert.

### E-Mail-Adresse bestätigen {#confirm-email}

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

Bestätigt die E-Mail-Adresse des Benutzers mit dem Token aus der Verifizierungs-E-Mail. `GET` ist der anklickbare Link in der E-Mail: Er zeigt eine Ein-Klick-Seite und ändert nichts. Die Schaltfläche der Seite sendet das Token per `POST`, und der Browser wird auf `/login?email_confirmed=1` weitergeleitet. Ein Programm, das `POST` aufruft, erhält JSON (das Token kann auch in einem JSON-Body als `{ "token": "..." }` übergeben werden); die Antwort enthält einen optionalen `appLink` (Ziel für „Weiter zur App“). Eine Bestätigung, die die [Übernahme eines passwortlosen Kontos](user-upgrade) abschließt, führt stattdessen zur Wahl eines Passworts: Der Browser wird auf `/login/reset-password?p={token}` weitergeleitet, und die JSON-Antwort enthält die vollständige Adresse dieser Seite als `setPasswordUrl` (sonst `null`). Bei einem bereits bestätigten Konto verbraucht das Drücken der Schaltfläche den Link nicht, es sei denn, dieser Klick schließt die Übernahme eines passwortlosen Kontos ab: Bis der Link abläuft, sich die Adresse des Kontos ändert oder etwas anderes den Security Stamp des Kontos ändert (etwa ein Zurücksetzen des Passworts), nimmt erneutes Drücken jede dann offene Einladung an.

Stammte die Registrierung aus einer Anmeldung, behält jede `/login`-Adresse, zu der der Browser geführt wird, diese Anmeldung: `continue_client` nennt den Client und `returnUrl` enthält die Anfrage, zu der zurückzukehren ist, jeweils sofern die Registrierung eine Angabe dazu hatte. Eine `returnUrl` mit mehr als 2048 Zeichen wird weggelassen. Das gilt für die Weiterleitung bei Erfolg, die `error=`-Weiterleitungen und den Anmeldelink in den Antworten „abgelaufen“ und „bereits bestätigt“ der Ein-Klick-Seite.

### Provider {#providers}

```
GET /api/auth/providers
```

Liefert die Liste der konfigurierten externen Identity Provider (zum Rendern von SSO-Schaltflächen):

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

Verbindungen mit konfigurierten `AllowedDomains` werden **ausgeschlossen**: Diese werden statt über eine Schaltfläche über die E-Mail-Adresse zuerst via `/api/auth/sso-check` erreicht. `turnstileSiteKey` ist gesetzt, wenn Cloudflare Turnstile konfiguriert ist (die Login-UI muss dann bei Anmelde-, Registrierungs- und Passwortanfragen ein `turnstileToken` senden).

### Abmelden {#logout}

```
POST /api/auth/logout
```

Beendet die Sitzung des Aufrufers auf dieselbe Weise wie `/connect/endsession`: Back-Channel-Logout-Tokens werden an die Relying Parties gesendet, die eine URI registriert haben, die für diese Sitzung ausgestellten Grants werden widerrufen, und das Auth-Cookie wird gelöscht. Erfordert Cookie-Authentifizierung und eine Anfrage vom selben Origin. Liefert `200`:

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` listet die Front-Channel-Logout-URLs auf, die der Aufrufer laden sollte (in versteckten iframes), um die Abmeldung im Browser abzuschließen; die Liste ist leer, wenn kein Client eine registriert hat. Siehe [Front-Channel-Logout](front-channel-logout).

Bei serverseitigen Sitzungen gilt: Kann die Sitzung nicht gelesen werden (ein Fehler des Speichers oder der Verschlüsselung ruhender Daten), wird nichts abgemeldet: Die Antwort ist `503 temporarily_unavailable` mit `Retry-After: 30`, und das Cookie bleibt erhalten. `/connect/endsession` und die SAML-Logout-Endpunkte antworten auf dieselbe Weise.

### Passwort vergessen {#forgot-password}

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

Liefert `200`, ob das Konto existiert oder nicht (Schutz vor Aufzählung), sofern die Anfrage nicht abgelehnt wird: zu viele Anfragen von einer Adresse (`429`), eine fehlgeschlagene Bot-Prüfung, wo eine konfiguriert ist (`400`), oder die unten genannte Anmelderegel (`403`). Keine davon hängt vom Konto ab. Existiert der Benutzer und hat er ein Passwort, oder hat ein Verzeichnis [die Adresse des Kontos geändert](scim#a-change-of-address) und niemand sie nachgewiesen, oder wurde die [Übernahme eines passwortlosen Kontos](user-upgrade) bestätigt und kein Passwort gewählt, wird eine E-Mail zum Zurücksetzen gesendet. An ein solches Konto wird nichts geschickt, wo das Zurücksetzen des Passworts [kein Weg hinein](scim#how-the-person-gets-back-in) ist.

Der optionale Query-Parameter `returnUrl` (`POST /api/auth/forgot-password?returnUrl=...`) ist die Anmeldung, die die Person gerade verlässt. Die Standard-Login-UI sendet ihn. Der Link zum Zurücksetzen führt ihn weiter:

| Die gesendete `returnUrl` | Der Link zum Zurücksetzen ergänzt |
|---|---|
| Ein Pfad auf diesem Server oder eine absolute URL des Origins des Issuers, höchstens 2048 Zeichen, ohne `request_uri` (eine gepushte Anfrage läuft nach wenigen Minuten ab) | `&returnUrl=...` |
| Jede andere, die eine `client_id` nennt | `&continue_client=...` |
| Alles andere oder keine | Nichts |

Schließt die [Anmelderegel](organizations#sign-in-rules) der Organisation der Adresse das Passwort aus, wird die Anfrage stattdessen mit dem `403` aus [Ablehnungen durch Anmelderegeln](#sign-in-rule-refusals) abgelehnt, und es wird keine E-Mail gesendet. Die Ablehnung gilt der Domain und verrät daher weiterhin nichts darüber, ob das Konto existiert.

### Passwort zurücksetzen {#reset-password}

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | Beschreibung |
|---|---|
| `weak_password` | Erfüllt die Anforderungen an die Passwortstärke nicht |
| `invalid_token` | Das Token ist fehlerhaft. Oder das Token ist nicht mehr gültig. Dazu zählen ein deaktiviertes Konto und ein Konto, dessen Passwort, Adresse oder zweite Faktoren während des Zurücksetzens von anderer Seite geändert wurden: Diese Änderung bleibt bestehen, und ein neuer Link ist nötig. Ein Link, der für ein bereits deaktiviertes Konto aufgerufen wird, wird nicht verbraucht: Er funktioniert, wenn das Konto innerhalb der Gültigkeitsdauer des Links wieder aktiviert wird. |
| `token_expired` | Das Token ist abgelaufen (standardmäßig 60 Minuten gültig, konfigurierbar über `Auth:PasswordResetExpiryMinutes`) |
| `concurrent_update` | Das Konto hat sich während des Schreibens des Passworts fortlaufend geändert (`409`). Es wurde nichts geändert, und der Link kann weiterhin verwendet werden. |
| `sign_in_method_not_allowed` | Die Organisation des gespeicherten Benutzers erlaubt kein Passwort (`403`, mit `allowedMethods`). Wird bei der Einlösung des Tokens geprüft, daher gilt es auch für einen Link, der vor der Regel verschickt wurde, und das Token wird nicht verbraucht. |
| `address_changed_contact_admin` | Die Domain der Adresse wird [an eine Verbindung geleitet](scim#how-the-person-gets-back-in), und das Konto, dessen [Adresse ein Verzeichnis geändert hat](scim#a-change-of-address) und niemand nachgewiesen hat, hat noch eine Unternehmensanmeldung, einen Passkey oder einen zweiten Faktor (`403`). Nichts wird entfernt, und das Token wird nicht verbraucht. Abgelehnt wird nur ein Konto, das noch eines dieser drei hat. Der Link einer Einladung, die erneut gesendet wurde, bevor die Domain geleitet wurde, funktioniert also weiterhin, weil das erneute Senden der Einladung sie alle bereits entfernt hatte. |

Bei einem Konto, dessen [Adresse ein Verzeichnis geändert hat](scim#a-change-of-address) und niemand nachgewiesen hat, funktioniert nur ein an die neue Adresse geschickter Link; jedes andere Token ergibt `invalid_token`. Seine Einlösung entfernt zuerst das frühere Passwort, zweite Faktoren, Passkeys, Unternehmensanmeldungen und Sitzungen, setzt dann das Passwort und bestätigt die Adresse.

Ein erfolgreiches Zurücksetzen hebt auch ein Flag `password_change_required` am Benutzer auf.

Ein per E-Mail versendeter Link, zum Zurücksetzen des Passworts oder als Einladung, wird nur eingelöst, solange das Konto noch die Adresse hat, an die er gesendet wurde: Sobald sich die Adresse geändert hat, lautet die Antwort `400 invalid_token`. Von einem früheren Release versendete Links vermerken nicht, wohin sie gingen, und funktionieren wie bisher.

### Sitzung {#session}

```
GET /api/auth/session
```

Liefert Informationen zur aktuellen Sitzung, wenn der Aufrufer authentifiziert ist:

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

Liefert `401`, wenn er nicht authentifiziert ist.

### Apps {#apps}

```
GET /api/auth/apps
```

Liefert die Anwendungslinks des Mandanten für den Starter „Zurück zur App“ auf der Kontoseite: aktivierte Clients, die eine Home-URI haben (`initiateLoginUri` hat Vorrang vor `clientUri`). Jeder Eintrag ist `{ clientId, clientName, homeUri, logoUri, isDefault }`; genau eine App ist als Standard markiert (der gekennzeichnete Client oder der einzige Client mit einer Home-URI). Erfordert Cookie-Authentifizierung.

### Profil (Self-Service) {#profile-self-service}

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

Der authentifizierte Benutzer liest bzw. aktualisiert seine eigenen, nicht sensiblen Profilfelder: `firstName`, `lastName`, `companyName`, `phone`, `locale`. Felder mit null bleiben unverändert; E-Mail-Adresse, Passwort, Rollen, Aktivstatus und Organisation sind hier **nicht** bearbeitbar. Beide liefern das Profil `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`. `GET` liefert außerdem `accountExport` und `accountErasure`, die angeben, ob die Kontoseite den Datenexport und die Kontolöschung anbietet (siehe [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)). Trifft ein `PATCH` auf eine andere Änderung des Kontos, wird er auf dieser erneut angewendet; ändert sich das Konto fortlaufend, lautet die Antwort `409 concurrent_update` und es wird nichts geschrieben. Ein Feld, das mit dem Wert gesendet wird, den das Konto beim Lesen durch die Anfrage hatte, bleibt so, wie die andere Änderung es gesetzt hat.

### Sitzungen (Self-Service) {#sessions-self-service}

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

Listet die eigenen SSO-Sitzungen des authentifizierten Benutzers auf und beendet sie. Dafür sind serverseitige Sitzungen nötig, die Opt-in sind: Rufen Sie `AddAuthagonalServerSideSessions(configuration)` nach `AddAuthagonal` auf (Azure Table Storage, liest `Storage:ConnectionString` oder `Storage:TableServiceUri`), oder registrieren Sie Ihr eigenes `ITicketStore` und `IUserSessionRegistry`. Ohne Registry liefert `GET` eine leere Liste, `revoke-others` liefert `{ "revoked": 0 }`, und `DELETE` liefert `404 not_supported`. Die Routen `DELETE` und `POST` erfordern eine Anfrage vom selben Origin. Meldet sich ein Browser an, dessen Cookie eine Sitzung nennt, die nicht gelesen oder dekodiert werden kann, wird diese Sitzung entfernt, sodass eine Kopie des alten Cookies danach nichts mehr öffnet. Die Anmeldung liest die alte Sitzung nicht und wartet höchstens 2 Sekunden auf das Entfernen. Sie gelingt auch dann, wenn das Entfernen fehlschlägt oder länger dauert: Eine Warnung wird protokolliert, und das alte Cookie öffnet die alte Sitzung, sobald sie gelesen werden kann, bis sie abläuft. Gehörte die alte Sitzung einem anderen Benutzer, bleibt ihr Eintrag in dessen Liste, bis er abläuft oder widerrufen wird. Mit dem Entfernen der alten Sitzung verschwindet ihr Eintrag aus der Liste, ihre Grants bleiben jedoch bestehen: Sie gelten bis zu ihrem Ablauf, und `POST /revoke-others` oder das Entfernen der Einwilligung für die Anwendung beendet sie. Auch eine Anmeldung über eine lesbare Sitzung entfernt diese, und schlägt das Entfernen fehl, schlägt die Anmeldung fehl. Läuft es nach 2 Sekunden noch, wird es zu Ende geführt, und die Anmeldung geht weiter: Bis dahin öffnet das alte Cookie weiterhin die alte Sitzung, und schlägt das Entfernen fehl, tut es das, bis die Sitzung abläuft oder widerrufen wird.

`GET` liefert die Sitzungen, die mit der jüngsten Aktivität zuerst:

```json
{
  "sessions": [
    {
      "sessionId": "...",
      "current": true,
      "createdAt": "2026-10-01T02:11:40+00:00",
      "lastSeenAt": "2026-10-04T05:30:12+00:00",
      "expiresAt": "2026-10-08T02:11:40+00:00",
      "ip": "203.0.113.7",
      "userAgent": "Mozilla/5.0 ..."
    }
  ]
}
```

`DELETE` beendet eine Sitzung und liefert `{ "revoked": 1 }` oder `404 session_not_found`. `POST /revoke-others` beendet jede Sitzung außer der des Aufrufers und liefert `{ "revoked": <count> }`. Beide benachrichtigen außerdem die Relying Parties jeder beendeten Sitzung (Back-Channel- und Front-Channel-Logout) und widerrufen die daran gebundenen Grants, sodass auf diesem Gerät gehaltene Refresh Tokens nicht mehr funktionieren. Die Kontoseite der Login-UI zeigt diese Liste an, wenn eine Registry registriert ist.

`POST /revoke-others` beendet auch die Geräte, die über den [Device Flow](#device-authorization-rfc-8628) von diesem Browser aus genehmigt wurden. Ein solches Gerät trägt die `sid` dieses Browsers, und seine Refresh-Grants vermerken über jede Rotation hinweg, dass sie aus dem Device Flow stammen; sie werden widerrufen, zusammen mit den darunter ausgestellten Access Tokens. Ein Refresh-Grant der aktuellen Sitzung, der nicht vermerkt, wie er ausgestellt wurde (von einer früheren Version geschrieben), wird ebenfalls beendet, weil er zu einem Gerät gehören kann: Eine Relying Party, die vor dem Upgrade von diesem Browser aus angemeldet wurde, meldet sich erneut an. Für die aktuelle Sitzung wird kein Back-Channel-Logout gesendet, und ein genehmigtes Gerät, das seine Tokens noch nicht erhalten hat, bekommt sie weiterhin.

Die Grants werden über die `sid` zugeordnet, die sie tragen. Die Grants einer Sitzung, deren `sid` sich nicht ermitteln lässt (ein von einer früheren Version geschriebener Eintrag, dessen Ticket dieser Knoten nicht lesen kann, oder eine Anmeldung ohne `sid`-Claim), bleiben bestehen. Eine eigene Registry, deren `SessionId` nicht diese `sid` ist, setzt `SessionDescriptor.GrantSessionId`. Die Bibliothek hat keine Admin-Route, die eine einzelne Sitzung beendet: Ein Host, der das über `IUserSessionRegistry.RevokeAsync` tut, entfernt deren Grants mit `GrantRevocation.RevokeSessionGrantsAsync` und diesem Wert.

### SSO-Prüfung {#sso-check}

```
GET /api/auth/sso-check?email=user@acme.com
```

Prüft, ob die Domain der E-Mail-Adresse SSO erfordert:

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

Wenn SSO nicht erforderlich ist:

```json
{
  "ssoRequired": false
}
```

### Anmeldemethoden {#sign-in-methods}

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

Anonym wie die SSO-Prüfung und allein aus der Domain der E-Mail-Adresse gelesen; sie sagt also nie, ob ein Konto existiert. Sie beantwortet, welche Methoden die [Anmelderegel](organizations#sign-in-rules) einer Organisation dieser Adresse erlaubt, damit die Login-App nur diese anzeigen kann, mit einem Hinweis, dass die Organisation die Anmeldung ihrer Mitglieder einschränkt:

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` ist `password`, `passkey`, `oidc` oder `saml`; `id` ist `password`, `passkey` oder die Verbindungs-ID, und `name` der Anzeigename der Verbindung. Sonst wird nichts über die Regel zurückgegeben: keine Mandanten-IDs, keine Pins, keine Organisation. Eine Adresse ohne Regel, eine fehlerhafte und eine fehlende beantworten `{ "restricted": false, "methods": [] }`, und die Login-App zeigt wie zuvor jede Methode. Die Abfrage ist ein Hinweis für eine Login-Oberfläche. Die Durchsetzung hängt nicht von ihr ab, weil jeder Zugang die Regel selbst fragt.

### Ablehnungen durch Anmelderegeln {#sign-in-rule-refusals}

Wenn die [Anmelderegel](organizations#sign-in-rules) einer Organisation eine Anmeldung ablehnt, antworten Passwort-Login, Abschluss der passwortlosen Anmeldung, Registrierung, Passwort vergessen und Passwort zurücksetzen mit `403`:

```json
{
  "error": "sign_in_method_not_allowed",
  "error_description": "Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
  "allowedMethods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" },
    { "id": "password", "type": "password", "name": "Email and password" }
  ]
}
```

| `error` | Bedeutung |
|---|---|
| `sign_in_method_not_allowed` | Die Methode gehört nicht zu den von der Regel erlaubten. `error_description` nennt die erlaubten. |
| `sign_in_account_not_managed` | Die Verbindung ist erlaubt, aber ihr Token stammt nicht aus dem gepinnten Entra-Mandanten (`tid`) oder der gehosteten Domain der Organisation (`hd`) oder trägt keinen solchen Claim. `error_description` nennt das Konto, das stattdessen zu verwenden ist. |

`allowedMethods` listet, was die Regel erlaubt, in der Form der obigen Abfrage: zuerst Verbindungen, dann der Passkey, dann das Passwort. `error_description` ist englisch; eine Login-Oberfläche sollte daher ihre eigene Übersetzung von `error` anzeigen.

Der OIDC-Callback und der SAML-ACS lehnen per Weiterleitung ab, bevor ein Benutzer angelegt wird, und zwar an die Rücksprungadresse der Anmeldung. Im gewöhnlichen Ablauf ist das `/connect/authorize`, das der Login-App `?error=<code>` ohne die Beschreibung schickt; eine eigene Login-Oberfläche sollte daher zu dem Code ihren eigenen Satz anzeigen. Eine Anmeldung, die mit `idp_hint` gestartet oder vor jeder Anmeldung zur Verbindung einer Organisation geleitet wurde, gibt den Fehler stattdessen an die Anwendung zurück, an deren `redirect_uri`.

Eine Unternehmensanmeldung, die ein Konto schon hat und die dessen [geänderte Adresse](scim#a-change-of-address) nicht nachweist, kommt auf demselben Weg zurück, mit `error=address_changed`: an die Login-App als `?error=address_changed` oder an die Anwendung an deren `redirect_uri`, mit einer `error_description`. Wo das Zurücksetzen des Passworts [kein Weg hinein](scim#how-the-person-gets-back-in) ist, lautet der Code an beiden Stellen `address_changed_contact_admin`.

Eine bestehende Sitzung wird erneut gegen die Regel geprüft. Bei `/connect/authorize` wird eine Sitzung, deren Methode nicht mehr erlaubt ist, abgemeldet und zur Anmeldung geschickt (`login_required` bei `prompt=none`), und ein Refresh wird mit `invalid_grant` abgelehnt, während der Grant erhalten bleibt, sodass die Sitzung zurückkehrt, wenn die Regel die Methode der Sitzung wieder erlaubt. Ein Token, das `POST /api/v1/token` ausgestellt hat, ist ausgenommen. Siehe [Eine Sitzung wird erneut geprüft](organizations#a-session-is-checked-again).

### Passwortrichtlinie {#password-policy}

```
GET /api/auth/password-policy
```

Liefert die Passwortanforderungen des Servers (konfiguriert über `PasswordPolicy` in den Einstellungen):

```json
{
  "rules": [
    { "rule": "minLength", "value": 8, "label": "At least 8 characters" },
    { "rule": "uppercase", "value": null, "label": "Uppercase letter" },
    { "rule": "lowercase", "value": null, "label": "Lowercase letter" },
    { "rule": "digit", "value": null, "label": "Number" },
    { "rule": "specialChar", "value": null, "label": "Special character" }
  ]
}
```

Die Standard-Login-UI ruft diesen Endpunkt auf der Seite zum Zurücksetzen des Passworts ab, um die Anforderungen dynamisch anzuzeigen.

## Standardanforderungen an Passwörter {#default-password-requirements}

Mit der Standardkonfiguration müssen Passwörter alle folgenden Anforderungen erfüllen:

- Mindestens 8 Zeichen
- Mindestens ein Großbuchstabe
- Mindestens ein Kleinbuchstabe
- Mindestens eine Ziffer
- Mindestens ein nicht alphanumerisches Zeichen
- Mindestens 2 verschiedene Zeichen

Diese lassen sich über den Konfigurationsabschnitt `PasswordPolicy` anpassen, siehe [Konfiguration](configuration).

## MFA-Endpunkte {#mfa-endpoints}

### MFA-Verifizierung {#mfa-verify}

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

Verifiziert eine MFA-Abfrage. Bei Erfolg wird das Auth-Cookie gesetzt, und die Benutzerinformationen werden zurückgegeben. Stammt die Abfrage von einer Passwortanmeldung eines Benutzers, der zur Änderung seines Passworts markiert ist, wird ein korrekter Code stattdessen mit `403 password_change_required` und einem `resetToken` beantwortet (die Abfrage wird verbraucht, und es wird kein Cookie gesetzt; siehe [Anmelden](#login)). Ein seit dem ersten Anmeldeschritt deaktiviertes Konto erhält `403 account_disabled`, bevor ein Code geprüft oder verbraucht wird.

**Methoden:**

| `method` | Erforderliche Felder | Beschreibung |
|---|---|---|
| `totp` | `code` (6 Ziffern) | Zeitbasiertes Einmalpasswort aus einer Authenticator-App |
| `webauthn` | `assertion` (JSON-String) | WebAuthn-Assertion-Antwort von `navigator.credentials.get()` |
| `recovery` | `code` (`XXXX-XXXX`) | Einmaliger Wiederherstellungscode (wird bei Verwendung verbraucht) |

**Semantik von Wiederholungen:** Ein falscher Code verbraucht die Abfrage **nicht**; der Code wird zuerst geprüft, und die Abfrage wird erst bei Erfolg verbraucht, sodass der Benutzer es nach einer vertippten Ziffer mit derselben `challengeId` erneut versuchen kann (`401 invalid_code` / `assertion_failed`). Jede Abfrage toleriert **5 Fehlversuche**; der 5. Fehlschlag verbraucht sie und liefert `401 too_many_attempts`, was eine neue Anmeldung erzwingt (damit ist ein Brute-Force-Angriff auf TOTP auf 5 Versuche pro Abfrage begrenzt). Abfragen laufen außerdem ab (standardmäßig nach 5 Minuten, `Auth:MfaChallengeExpiryMinutes`); eine abgelaufene, unbekannte oder bereits verbrauchte `challengeId` liefert `invalid_challenge`. TOTP-Codes sind zusätzlich gegen Wiederverwendung geschützt: Ein Code aus einem bereits genutzten Zeitschritt wird abgelehnt.

Falsche Faktoren zählen auf dieselbe Kontosperre wie falsche Passwörter (`Auth:MaxFailedAttempts`), und ein gesperrtes Konto wird hier mit `423 locked_out` abgewiesen. Bei einem Konto mit zweitem Faktor lässt der Passwortschritt den Zähler unverändert; er wird zurückgesetzt, wenn die Anmeldung abgeschlossen ist.

### Faktoren ändern {#changing-factors}

Hat das Konto einen aktiven zweiten Faktor, benötigen `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` und `DELETE credentials/{credentialId}` eine Sitzung, die eine Multi-Faktor-Authentifizierung abgeschlossen hat, und liefern andernfalls `403`:

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

Der erste Faktor kann aus einer Sitzung eingerichtet werden, die nur per Passwort angemeldet ist. Der Security Stamp wird rotiert, bevor der Faktor aktiv wird, sodass andere Sitzungen enden, und die aktuelle wird neu ausgestellt. Diese Endpunkte antworten auf eine Sitzung, die unter einem früheren Stamp ausgestellt wurde, mit `401`. Ein Setup-Token, das unter einem früheren Stamp ausgestellt wurde, wird mit `401` beantwortet, solange das Konto keinen aktiven zweiten Faktor hat, und mit `403` `mfa_required`, sobald es einen hat. `/api/auth/mfa/verify` beantwortet eine unter einem früheren Stamp ausgestellte Abfrage mit `invalid_challenge`. Ein vor der Einrichtung versendeter Link zur E-Mail-Bestätigung funktioniert ebenfalls nicht mehr. Ein Benutzer mit Passwort bestätigt die Adresse über das Zurücksetzen des Passworts; für ein Konto ohne Passwort sendet ein Administrator eine neue Bestätigungs-E-Mail (`POST /api/v1/profile/{userId}/send-verification-email`, siehe [Admin-API](admin-api#send-verification-email)).

### MFA-Status {#mfa-status}

```
GET /api/auth/mfa/status
```

Liefert die eingerichteten MFA-Methoden des Benutzers. Erfordert Cookie-Authentifizierung oder den Header `X-MFA-Setup-Token`.

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

`offered` ist `false`, wenn die `MfaPolicy` jedes Clients `Disabled` ist; MFA ist für den Mandanten dann ausgeschaltet, und die Einrichtungs-UI kann sich ausblenden. Einträge für Wiederherstellungscodes tragen zusätzlich `isConsumed`.

### TOTP-Einrichtung {#totp-setup}

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

Ist die Bestätigung der letzte Schritt einer Passwortanmeldung eines Benutzers, der zur Änderung seines Passworts markiert ist (sie erfolgte mit einem Setup-Token), bleibt die Einrichtung bestehen, das Setup-Token ist verbraucht, und die Antwort lautet `403 password_change_required` mit einem `resetToken` (siehe [Anmelden](#login)). Die WebAuthn-Bestätigung unten verhält sich genauso.

Mit einem Setup-Token schließt die Bestätigung eine Anmeldung ab; ein gesperrtes Konto wird daher mit `423 locked_out` abgewiesen, so wie `/api/auth/mfa/verify` es abweist. Dies gilt auch für die WebAuthn-Bestätigung unten.

Das Bestätigen eines ersten Faktors schaltet auch die Multi-Faktor-Authentifizierung für das Konto ein. Lässt sich das nicht schreiben, weil sich das Konto fortlaufend ändert, wird der Faktor wieder entfernt, und die Antwort ist `409 concurrent_update`: Nichts wurde eingerichtet. Beginnen Sie die Einrichtung erneut aus derselben Sitzung oder mit demselben Setup-Token, das weiterhin zum ursprünglichen Zeitpunkt abläuft; hat inzwischen jemand anderes die Sitzungen des Kontos beendet, melden Sie sich erneut an. Das gilt auch für die WebAuthn-Bestätigung unten.

### Einrichtung von WebAuthn / Passkeys {#webauthn--passkey-setup}

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

Die Einrichtung eines Passkeys erfordert **zuerst einen bestätigten TOTP-Berechtigungsnachweis** (`400 totp_required_first`). Passkeys sind eine gerätebezogene Komfortfunktion, die auf einem portablen Basisfaktor aufsetzt; ein Konto kann daher nie nur noch einen Passkey haben und an ein Gerät gebunden sein. Benutzer, deren E-Mail-Domain über SSO geleitet wird, können keinen lokalen Passkey einrichten (`400 sso_managed`), da dieser den IdP des Mandanten umgehen würde. Eine Credential-ID, die bereits für **irgendein** Konto registriert ist, auch für das des einrichtenden Benutzers selbst, wird mit `409 credential_already_registered` abgelehnt, denn ein Duplikat würde den Signaturzähler dieses Berechtigungsnachweises neu starten und einen Suchindexeintrag zwischen zwei Zeilen teilen.

### Wiederherstellungscodes {#recovery-codes}

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

Erzeugt 10 einmalige Wiederherstellungscodes. Erfordert, dass mindestens eine primäre Methode (TOTP oder WebAuthn) eingerichtet ist. Eine erneute Erzeugung ersetzt alle bestehenden Wiederherstellungscodes.

### MFA-Berechtigungsnachweis entfernen {#remove-mfa-credential}

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

Entfernt einen bestimmten MFA-Berechtigungsnachweis. Wird die letzte primäre Methode entfernt, wird MFA für den Benutzer deaktiviert. Erfordert eine echte Cookie-Sitzung; ein Setup-Token wird mit `403 session_required` abgelehnt (Setup-Tokens dienen nur dazu, einen ersten Faktor hinzuzufügen, niemals dazu, MFA abzuschwächen).

### Passwortlose Anmeldung per Passkey {#passwordless-passkey-login}

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

Anmeldung mit auffindbaren Berechtigungsnachweisen (residente Passkeys) ohne vorherigen Benutzerkontext: `begin` stellt eine Assertion-Abfrage mit leerer `allowCredentials`-Liste aus, und `complete` ermittelt den Benutzer **anhand** des gewählten Passkeys, prüft die Assertion und meldet ihn an (die Sitzung trägt die MFA-Markierung, denn ein Passkey ist eine phishingresistente starke Authentifizierung). Weil vor dem Ablauf kein Benutzer identifiziert wurde, macht WebAuthn §7.2 Schritt 6 das User Handle des Authenticators hier verpflichtend: Eine Assertion ohne User Handle wird mit `401 user_handle_required` abgelehnt, und eine, die ein anderes Konto als den Besitzer des Berechtigungsnachweises nennt, mit `401 credential_not_found`. Wird die E-Mail-Domain des ermittelten Benutzers über SSO geleitet, wird die Anmeldung mit `409 sso_required` + `redirectUrl` abgelehnt, damit ein lokaler Passkey einen erzwungenen IdP nicht umgehen kann.

Schließt die [Anmelderegel](organizations#sign-in-rules) der Organisation des Benutzers den Passkey aus, wird `complete` mit dem `403` aus [Ablehnungen durch Anmelderegeln](#sign-in-rule-refusals) abgelehnt, nach der Prüfung `sso_required`. Eine Passkey-Anmeldung zählt als `passkey`.

Solange ein [Wechsel der Adresse](scim#a-change-of-address) durch ein Verzeichnis nicht nachgewiesen ist, wird ein Passkey, der diese Prüfungen besteht, mit `403 address_changed` beantwortet, oder mit `403 address_changed_contact_admin`, wo eine [Anmelderegel](organizations#sign-in-rules) das Passwort ausschließt.

## Geräteautorisierung (RFC 8628) {#device-authorization-rfc-8628}

### Gerätecode anfordern {#request-device-code}

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

Liefert einen Gerätecode, einen Benutzercode und eine Verifizierungs-URI:

```json
{
  "device_code": "abc123...",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://auth.example.com/device",
  "verification_uri_complete": "https://auth.example.com/device?user_code=ABCD-EFGH",
  "expires_in": 300,
  "interval": 5
}
```

Nennt der Client ein [Branding-Set](branding#branding-sets), endet `verification_uri_complete` zusätzlich auf `&client_id=...`, damit die Anmeldeseiten dieses Set tragen können. `GET /device` reicht `user_code` und `client_id` an die `/device`-Seite der Login-App weiter. `verification_uri` enthält nie einen Client.

`expires_in` stammt aus dem `DeviceCodeLifetimeSeconds` des Clients (Standard 300). Das Gerät zeigt dem Benutzer die `verification_uri` und den `user_code` an und fragt dann den Token-Endpunkt mit dem `device_code` ab, nicht häufiger als im Abstand von `interval` Sekunden, sonst antwortet der Token-Endpunkt mit `slow_down` (RFC 8628 §3.5). Solange der Benutzer noch nicht zugestimmt hat, liefert der Token-Endpunkt `authorization_pending`. Der Benutzer ruft die Verifizierungs-URI auf, meldet sich an und gibt den Benutzercode ein, um zuzustimmen.

### Die Anfrage vor der Zustimmung anzeigen {#show-the-request-before-approving}

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

Erfordert Cookie-Authentifizierung. Beschreibt, was der Code gewähren würde, sodass der Zustimmungsbildschirm dem Benutzer vor der Zustimmung zeigen kann, welche Anwendung anfragt (ein von einem Angreifer gestarteter Device Flow, dem bei einer undurchsichtigen Abfrage zugestimmt wird, ist das Muster der erschlichenen Zustimmung, vor dem RFC 8628 §5.4 warnt):

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` ist das, was tatsächlich gewährt würde, nach der benutzerbezogenen Rollenprüfung für rollenbeschränkte Scopes, nicht die rohe Anfrage. Fehler: `401 not_authenticated`, `400 user_code_required`, `400 invalid_user_code` (unbekannt, verbraucht oder abgelaufen), `400 expired`. Der Endpunkt teilt sich das Kontingent der Ratenbegrenzung mit der Zustimmung (siehe unten).

### Gerät zulassen {#approve-device}

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

Erfordert Cookie-Authentifizierung und eine Anfrage vom selben Origin. `scopes` ist optional (durch Leerzeichen getrennt): Es kann das, worauf der Benutzer Anspruch hat, nur einschränken, nie erweitern, und wird es weggelassen, wird alles gewährt, worauf Anspruch besteht. Lässt den Gerätecode für den aktuellen Benutzer zu und liefert `200 { "approved": true }`. Das Gerät kann den Gerätecode dann am Token-Endpunkt mit dem Grant-Typ `urn:ietf:params:oauth:grant-type:device_code` gegen Tokens eintauschen.

Der übermittelte Code wird vor der Suche gemäß RFC 8628 §6.1 normalisiert: Er wird in Großbuchstaben umgewandelt, und jedes Zeichen außerhalb des 31 Zeichen umfassenden Code-Alphabets wird verworfen. `ABCD-EFGH`, `abcd-efgh`, `ABCDEFGH`, `ABCD EFGH` und eine Kopie, bei der der Bindestrich zu einem Geviertstrich geworden ist, sind alle derselbe Code. Der Bindestrich dient nur dazu, den Code leichter vorlesen zu können.

| Status | `error` | Bedeutung |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | Wie bei `info` |
| 401 | `not_authenticated` | Der Security Stamp des Kontos hat sich seit der Anmeldung dieser Sitzung geändert, oder der Benutzer ist deaktiviert oder gelöscht. Die Sitzung wird abgemeldet |
| 400 | `invalid_scope` | `scopes` wurde angegeben, enthält aber keinen Scope, auf den der Benutzer Anspruch hat |
| 403 | `access_denied` | Der Benutzer hat auf keinen der angeforderten Scopes Anspruch (`Scope.AllowedRoles`) |
| 403 | `mfa_enrolment_required` | Die wirksame MFA-Richtlinie des Clients ist `Required`, und der Benutzer hat keinen zweiten Faktor; richten Sie ihn ein und stimmen Sie dann erneut zu |

Die Eingabe ist auf zehn Versuche pro Minute und Subjekt begrenzt (RFC 8628 §5.1), gemeinsam für `info`, `approve` und `deny`; der elfte liefert `429`. Dieser Zähler gilt mit dem standardmäßigen prozessinternen Ratenbegrenzer pro Knoten; ein Deployment mit mehreren Replikaten sollte die Begrenzung daher zusätzlich am Edge durchsetzen.

### Gerät ablehnen {#deny-device}

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

Erfordert Cookie-Authentifizierung und eine Anfrage vom selben Origin. Hält die Ablehnung des Benutzers fest und liefert `200 { "success": true }`. Die nächste Abfrage des Token-Endpunkts durch das Gerät erhält bis zum Ablauf des Codes `access_denied` (RFC 8628 §3.5) statt `authorization_pending`. Dieselben Fehler und dasselbe Kontingent der Ratenbegrenzung wie bei `info`.

## Token-Introspection (RFC 7662) {#token-introspection-rfc-7662}

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

Oder mit formularkodierten Anmeldedaten:

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

Liefert die Metadaten des Tokens:

```json
{
  "active": true,
  "sub": "user-id",
  "client_id": "my-app",
  "scope": "openid profile",
  "iss": "https://auth.example.com",
  "exp": 1234567890,
  "iat": 1234567890,
  "token_type": "Bearer"
}
```

Inaktive oder ungültige Tokens liefern `{ "active": false }`. Unterstützt werden sowohl JWT-Access-Tokens als auch opake Refresh Tokens.

Hat ein Verzeichnis dem Konto des Tokens eine andere E-Mail-Adresse gegeben, lautet die Antwort `{ "active": false }`, bis die neue Adresse nachgewiesen ist, und sie bleibt es auch danach für ein Token von vor dem Nachweis (siehe [Ein Wechsel der Adresse](scim#a-change-of-address)).

Ein Server, der keinen Signaturschlüssel gelesen hat, kann ein JWT nicht beurteilen und antwortet mit `503` `temporarily_unavailable` und `Retry-After: 30`, nicht mit `{ "active": false }`; ein Refresh Token, für das kein Schlüssel nötig ist, wird weiterhin geprüft.

Lässt sich beim Beurteilen des Tokens ein Store nicht lesen, schlägt die Anfrage mit `500` `server_error` fehl, damit `{ "active": false }` nie die Antwort für ein Token ist, das niemand prüfen konnte. Fragen Sie erneut an.

## Endpunkte für die Zustimmung {#consent-endpoints}

### Informationen zur Zustimmung {#consent-info}

```
GET /consent/info?client_id=my-app
```

Erfordert Cookie-Authentifizierung. Liefert die Details des Clients und die angeforderten Scopes für die Zustimmungsseite. Die Scopes werden nicht aus dem Query-String übernommen: Sie sind das Angebot, das der Autorisierungsendpunkt für diesen Benutzer und Client festgehalten hat (nach der Filterung nach Rollenberechtigung), sodass ein manipulierter Link den Namen eines vertrauenswürdigen Clients nicht über eine vom Aufrufer gewählte Berechtigungsliste setzen kann.

```json
{
  "clientId": "my-app",
  "clientName": "My Application",
  "description": null,
  "clientUri": null,
  "logoUri": null,
  "scopes": ["openid", "profile", "email"],
  "scopeDetails": [
    { "name": "openid", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "profile", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "email", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null }
  ]
}
```

`scopeDetails` verläuft parallel zu `scopes` (gleiche Reihenfolge, ein Eintrag pro Scope), sodass eine Login-App, die nur `scopes` liest, weiter funktioniert. Jeder Eintrag trägt die für diesen Scope registrierte Darstellung:

| Feld | Bedeutung |
|---|---|
| `name` | Der Name des Scopes, wie in `scopes`. |
| `displayName` | Der registrierte Anzeigename oder `null`, wenn der Scope nicht registriert ist. |
| `description` | Die registrierte Beschreibung oder `null`. |
| `emphasize` | `true`, wenn der Scope als folgenreich registriert ist, sodass der Bildschirm die Aufmerksamkeit darauf lenken darf. Standardmäßig `false`. |
| `required` | `true`, wenn der Scope als nicht ablehnbar registriert ist: Der Bildschirm zeigt ihn angehakt und gesperrt. Standardmäßig `false`. |
| `group` | Die Überschrift, unter der der Scope einzuordnen ist, oder `null`, um ihn für sich allein anzuzeigen. |

Ein nicht registrierter Scope ergibt `null` für `displayName`, `description` und `group` sowie `false` für die beiden Flags, und die Login-App greift auf ihre eigenen Formulierungen zurück. Wie Sie die Formulierungen registrieren, steht unter [Scopes](scopes).

Fehler:

| Status | Body | Wann |
|---|---|---|
| `401` | keiner | Kein angemeldeter Benutzer. |
| `404` | `{ "error": "client_not_found" }` | Unbekannte `client_id`. |
| `400` | `{ "error": "no_pending_consent_request" }` | Für diesen Benutzer und Client gibt es kein gültiges Zustimmungsangebot (es wurde keines festgehalten, oder es ist abgelaufen). |

### Zustimmung übermitteln {#submit-consent}

```
POST /consent
Content-Type: application/json

{
  "clientId": "my-app",
  "decision": "allow",
  "scopes": ["openid", "profile", "email"],
  "returnUrl": "/connect/authorize?..."
}
```

Hält die Zustimmungsentscheidung des Benutzers fest (erfordert Cookie-Authentifizierung) und liefert `{ "redirect": "..." }`, wohin die SPA navigieren soll. Bei einer Zustimmung werden die gewährten Scopes gespeichert (gefiltert auf die `AllowedScopes` des Clients, sodass ein manipulierter Body keine Scopes festhalten kann, die der Client nicht anfordern könnte), und die Weiterleitung führt zurück in den Autorisierungsablauf. Bei `"decision": "deny"` führt die Weiterleitung zur `redirect_uri` des Clients mit dem Fehler `access_denied`. Ein gepushter Request (`request_uri`) wird genauso beantwortet, an die gepushte `redirect_uri` und mit dem gepushten `state`. Die Seite kann dieser Antwort unverändert folgen: Der Server setzt nur eine `redirect_uri` ein, die der Client registriert hat, oder `/`. Eine eigene Zustimmungsseite sollte sie nicht an die Home-URLs der Apps binden, wie `resolveRedirect` es tut, denn ein solcher Client braucht keine Home-URL und kann auf Loopback oder einem eigenen Schema liegen; lehnen Sie nur die Schemata ab, die Skript ausführen (`javascript:`, `data:`, `vbscript:`, `blob:`).

Eine Sitzung, bei deren Konto sich der Security Stamp geändert hat oder deren Benutzer deaktiviert oder gelöscht ist, hält nichts fest: Sie wird abgemeldet und erhält `401`.

### Grants auflisten {#list-grants}

```
GET /consent/grants
```

Liefert alle Anwendungen, die der Benutzer autorisiert hat:

```json
[
  {
    "clientId": "my-app",
    "clientName": "My Application",
    "scopes": ["openid", "profile", "email"],
    "consentedAt": "2026-04-09T12:00:00Z"
  }
]
```

### Grant widerrufen {#revoke-grant}

```
DELETE /consent/grants/{clientId}
```

Widerruft die Zustimmung für eine bestimmte Anwendung. Der Benutzer wird bei seiner nächsten Anmeldung erneut um Zustimmung gebeten.

## Discovery und Signaturschlüssel (JWKS) {#discovery-and-signing-keys-jwks}

Beide sind öffentlich und anonym zugänglich. Ein Resource Server verwendet sie, um die Tokens zu validieren, die dieser Server ausstellt.

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- Die beiden Metadatenpfade liefern dasselbe Discovery-Dokument; dessen `jwks_uri` ist `{issuer}/.well-known/openid-configuration/jwks`.
- Das JWKS listet jeden nicht abgelaufenen Signaturschlüssel auf (`kty`, `use`, `kid`, `alg` sowie `crv`/`x`/`y` für die EC-Schlüssel). Bei der Rotation wird der nächste Schlüssel Tage im Voraus veröffentlicht, sodass einer zwischengespeicherten Kopie nie der Schlüssel fehlt, mit dem ein Token signiert wurde.
- Antworten tragen `Cache-Control: public, max-age=3600`.
- Signiert wird ausschließlich mit ES256; die Discovery gibt `id_token_signing_alg_values_supported: ["ES256"]` an.
- Der Issuer stammt aus `ITenantContext`, die Schlüssel aus `IKeyManager`; ein mandantenfähiger Host mit einem Key Manager pro Mandant liefert daher Schlüssel pro Mandant aus.
- Ein Knoten, der keinen Signaturschlüssel gelesen hat, beantwortet die JWKS-Anfrage mit `503` `temporarily_unavailable` und `Retry-After: 30`, nicht mit einem leeren Schlüsselsatz.

## Verhalten des Autorisierungsendpunkts {#authorization-endpoint-behaviour}

`GET /connect/authorize` ist der Einstiegspunkt für den Authorization Code Flow. Zwei Verhaltensweisen sind für jeden wichtig, der dagegen einen Client oder eine Login-UI baut.

### Issuer in der Antwort (RFC 9207) {#issuer-in-the-response-rfc-9207}

Jede Weiterleitung zurück an die `redirect_uri` des Clients trägt einen Query-Parameter `iss` mit dem Issuer, sowohl bei Erfolg (neben `code` und `state`) als auch bei einem Fehler (neben `error`, `error_description` und `state`). Dasselbe gilt für die Fehlerweiterleitung, wenn ein Benutzer die Zustimmung unter `/consent` verweigert. Das Discovery-Dokument gibt dies mit `authorization_response_iss_parameter_supported: true` an. Ein Client, der mit mehreren Autorisierungsservern spricht, sollte `iss` mit dem Issuer vergleichen, bei dem er den Ablauf begonnen hat; genau das vereitelt den Mix-up-Angriff. Clients, die den Parameter ignorieren, sind nicht betroffen. Fehler, die auftreten, bevor eine vertrauenswürdige `redirect_uri` bekannt ist (unbekannte `client_id`, eine nicht registrierte Redirect-URI), werden als JSON-Fehlerbody statt als Weiterleitung zurückgegeben; dort gibt es also kein `iss`.

### `prompt` und `max_age` {#prompt-and-max_age}

| Anfrage | Verhalten |
|---|---|
| `prompt=login` | Eine bestehende Sitzung wird abgemeldet, und der Benutzer wird zur erneuten Authentifizierung zu `/login` geschickt. Der Wert `login` wird aus der `returnUrl` entfernt, damit die neue Anmeldung nicht in einer Schleife eine erneute Authentifizierung erzwingt; `consent` bleibt erhalten und wird nach der Anmeldung abgefragt. Bei einer [übertragenen Anfrage](par) reist der Prompt in der gespeicherten Nutzlast mit, und die Schleife wird aufgelöst, indem verlangt wird, dass die `auth_time` der Sitzung zum Zeitpunkt der Übertragung der Anfrage oder danach liegt (bei einer Anmeldung über einen Identitätsanbieter der Zeitpunkt, zu dem diese Anmeldung hier abgeschlossen wurde) |
| `prompt=select_account` | Wird wie `prompt=login` behandelt: Der Server hält eine Sitzung pro Browser, die Kontoauswahl ist also der Anmeldebildschirm |
| `prompt=create` | Ein nicht authentifizierter Benutzer wird statt zum Anmeldeformular zu `/login/register` geschickt. Eine bestehende Sitzung fährt einfach fort |
| `prompt=consent` | Der Zustimmungsbildschirm wird auch dann angezeigt, wenn ein gespeicherter Grant die Anfrage erfüllen würde, einmal pro Anfrage (die Markierung für die erfüllte Zustimmung ist nur einmal verwendbar) |
| `prompt=none` | Es wird nie eine UI angezeigt. Der Server antwortet mit einer Weiterleitung, die `login_required` (keine Sitzung), `interaction_required` (MFA-Step-up oder -Einrichtung nötig) oder `consent_required` (Zustimmung nötig) trägt |
| `max_age=N` | Ist die `auth_time` der Sitzung älter als `N` Sekunden, fehlt sie oder wurde sie von dem Identitätsanbieter, der die Sitzung angemeldet hat, [nicht angegeben](#a-provider-that-does-not-say-when-it-authenticated-the-user), wird der Benutzer genau wie bei `prompt=login` erneut authentifiziert. `max_age=0` authentifiziert immer erneut. Wird der Benutzer zur Anmeldung geschickt, wird `max_age` aus der `returnUrl` entfernt, damit die darauffolgende Anmeldung nicht zweimal verlangt wird |

`prompt=none` in Kombination mit einem anderen Wert wird mit `invalid_request` abgelehnt, ebenso jeder Wert außer `none`, `login`, `consent`, `select_account` und `create`. Der einbettbare `Authagonal.Protocol`-Host berücksichtigt `prompt=login`, `select_account`, `none` und `max_age` auf dieselbe Weise, hat aber keine Zustimmungsoberfläche und antwortet daher auf `prompt=consent` mit `consent_required`.

### Anmeldungen über einen Identitätsanbieter {#sign-ins-through-an-identity-provider}

Schickt Authorize den Benutzer zu einer SAML- oder OIDC-Verbindung, gehen `prompt=login` und `max_age` mit dem Request mit. Ein SAML-AuthnRequest trägt bei jedem der beiden `ForceAuthn="true"`. Ein Upstream-OIDC-Autorisierungsrequest trägt bei einem `max_age` `max_age=N` und bei `prompt=login` oder `max_age=0` `prompt=login`. Ein `prompt=login` ohne eigenes `max_age` sendet zusätzlich `max_age=0`, das laut OIDC Core gleichbedeutend ist, damit der Anbieter `auth_time` angeben muss. Die Föderationsendpunkte erreichen sie auf der `returnUrl` als `upstream_reauth` und `upstream_age_limit`; eine eigene Login-UI muss die `returnUrl` daher unverändert weiterreichen. Bei einer [übertragenen Anfrage](par) prüft der Server die übertragene Forderung außerdem selbst.

Die `auth_time` der Sitzung, und damit die des ID Tokens, ist der Zeitpunkt, zu dem der Anbieter nach eigener Angabe den Benutzer authentifiziert hat: der `AuthnInstant` der Assertion oder die `auth_time` des Upstream-id_token. Ein Wert, der später als jetzt liegt, wird als jetzt gelesen. Ein fehlender wird ebenfalls als jetzt gelesen, wenn der Request weder `prompt=login` noch `max_age` verlangt oder wenn die Verbindung das akzeptiert ([unten](#a-provider-that-does-not-say-when-it-authenticated-the-user)). Ein Bruchteil oder eine numerische Zeichenfolge wird abgerundet; ein Wert, der keine Zahl ist, wird mit `login_required` abgelehnt, wenn der Request einen der beiden Parameter enthielt, und andernfalls als fehlend gelesen. Wird hier ein zweiter Faktor abgeschlossen, verschiebt sie sich nicht.

Ist dieser Zeitpunkt für den Request zu alt (mehr als 5 Minuten bei `prompt=login`, mehr als `max_age` plus 5 Minuten bei `max_age`, wobei die 5 Minuten Uhrenabweichungen abdecken), wird keine Sitzung angelegt, und der Client erhält `error=login_required` an seiner Redirect-URI.

#### Ein Anbieter, der nicht angibt, wann er den Benutzer authentifiziert hat {#a-provider-that-does-not-say-when-it-authenticated-the-user}

Ein Upstream-id_token ohne `auth_time` oder eine Assertion ohne `AuthnInstant` kann `prompt=login` oder `max_age` nicht beantworten: Es wird keine Sitzung erzeugt und der Client erhält `error=login_required`, sowohl am Callback des Anbieters als auch beim Fortsetzen eines Pushed Requests. Eine Sitzung, die ein solcher Anbieter angemeldet hat, beantwortet auch ein späteres `max_age` nicht: Der Benutzer wird erneut zur Anmeldung geschickt, und der Anbieter muss den Zeitpunkt dann angeben. Ein Request ohne einen der beiden Parameter ist nicht betroffen.

- [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) sendet `auth_time` nur, wenn der Claim der App-Registrierung als optionaler Claim hinzugefügt wurde. Fügen Sie ihn hinzu.
- [Google](https://developers.google.com/identity/openid-connect/reference) sendet `auth_time` nur, wenn der Autorisierungsrequest ihn im Parameter `claims` anfordert, den Authagonal nicht hinzufügt, und dokumentiert weder `prompt=login` noch `max_age`. Müssen sich Clients, die eines von beiden senden, trotzdem über Google anmelden können, schalten Sie `AllowUnstatedAuthTime` für diese Verbindung ein.

`AllowUnstatedAuthTime` wird je Verbindung gesetzt, bei OIDC wie bei SAML, und ist standardmäßig aus. Ist die Einstellung an, wird ein fehlender Zeitpunkt akzeptiert, und `auth_time` ist der Zeitpunkt, zu dem die Anmeldung hier abgeschlossen wurde. Das zeigt nicht, dass der Anbieter den Benutzer erneut authentifiziert hat; ein Client, der `prompt=login` oder `max_age` sendet, erhält von dieser Verbindung also keine solche Zusicherung. Ein Zeitpunkt, den der Anbieter angibt, wird weiterhin geprüft. Setzen Sie die Einstellung beim Anlegen der Verbindung, nachträglich über die [Admin-API](admin-api) oder in der Seed-Konfiguration, deren Wert bei jedem Start geschrieben wird. Eine Sitzung, die entstanden ist, während sie an war, behält diese Ausnahme bis zu ihrem Ende.

Ohne einen der beiden Parameter wird vom Anbieter nichts verlangt, und `auth_time` ist weiterhin der Zeitpunkt, den der Anbieter meldet: Hat der Anbieter seine eigene Sitzung wiederverwendet, kann sie Stunden oder Tage alt sein. Der Server hat kein voreingestelltes Höchstalter für einen Client. Ein Client, der `auth_time` gegen eine eigene Grenze prüft, sollte diese Grenze als `max_age` senden.

## Eine eigene Login-UI bauen {#building-a-custom-login-ui}

Die Standard-SPA (`login-app/`) ist eine Implementierung dieser API. So bauen Sie Ihre eigene:

1. Stellen Sie Ihre UI unter den Pfaden `/login`, `/forgot-password`, `/reset-password`, `/consent`, `/device` bereit
2. Der Autorisierungsendpunkt leitet nicht authentifizierte Benutzer auf `/login?returnUrl={encoded-authorize-url}` weiter
3. Leiten Sie den Benutzer nach erfolgreicher Anmeldung (Cookie gesetzt) zur `returnUrl` weiter
4. Links zum Zurücksetzen des Passworts verwenden `{Issuer}/login/reset-password?p={token}` (die Login-SPA ist unter `/login` eingehängt), gefolgt von `&returnUrl=...` oder `&continue_client=...`, wenn die Anforderung mit einer Anmeldung kam (siehe [Passwort vergessen](#forgot-password)). Behalten Sie das auf Ihren Links zurück zur Anmeldung und zum erneuten Anfordern bei
5. Behalten Sie `returnUrl`, `continue_client` und die `client_id` der Geräteseite auf Ihren eigenen Links bei, auch in der `returnUrl`, mit der Sie eine abgemeldete Person zur Anmeldung schicken. [Branding-Sets](branding#how-a-page-finds-its-client) finden den Client daran
6. Der Fehler eines OIDC-Providers bei der Rückkehr landet auf `/login?error=oidc_error&error_description=...`, mit der `returnUrl` der Anmeldung, wenn der Host [Branding-Sets](branding#branding-sets) hat, die Anmeldung eine hatte und der zurückgegebene `state` mit dem Cookie des Browsers übereinstimmt

Ihre UI muss vom **selben Origin** wie die API ausgeliefert werden, weil:
- die Cookie-Authentifizierung `SameSite=Lax` + `HttpOnly` verwendet
- der Autorisierungsendpunkt auf `/login` (relativ) weiterleitet
- Links zum Zurücksetzen `{Issuer}/login/reset-password` verwenden

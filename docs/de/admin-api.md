---
layout: default
title: Admin-API
locale: de
---

# Admin-API

Admin-Endpunkte erfordern ein JWT-Access-Token mit dem Scope `authagonal-admin` (konfigurierbar über `AdminApi:Scope`).

Alle Endpunkte liegen unter `/api/v1/`.

## Das erste Admin-Token beschaffen {#bootstrapping-the-first-admin-token}

Jeder Endpunkt unter `/api/v1/*` erfordert ein Bearer Token mit dem Admin-Scope, doch die Admin-API selbst (ebenso wie die [dynamische Client-Registrierung](client-registration)) **verweigert das Anlegen oder Aktualisieren jedes Clients, der diesen Scope hält** (`403 forbidden_scope`). Ein zur Laufzeit angelegter Client kann sich also niemals zum Admin hochstufen. Der einzige Weg, ein Admin-Token auszustellen, ist ein **per Konfiguration angelegter Client**: Einträge im Konfigurationsabschnitt `Clients:` werden beim Start von `ClientSeedService` per Upsert geschrieben. Der Konfiguration wird vertraut; die Sperre für verbotene Scopes gilt nur für die Laufzeit-APIs.

Legen Sie in `appsettings.json` (oder über die entsprechenden Umgebungsvariablen bzw. den Secret Store) einen `client_credentials`-Client mit dem Admin-Scope an:

```json
{
  "Clients": [
    {
      "Id": "admin-cli",
      "Name": "Admin CLI",
      "ClientSecret": "a-long-random-secret",
      "GrantTypes": ["client_credentials"],
      "Scopes": ["authagonal-admin"]
    }
  ]
}
```

(`ClientSecret` wird beim Start gehasht; geben Sie stattdessen `SecretHashes` an, wenn Sie in der Konfiguration nur einen vorab gehashten Wert halten möchten. `ClientId`/`ClientName`/`AllowedGrantTypes`/`AllowedScopes` werden als Aliasse für `Id`/`Name`/`GrantTypes`/`Scopes` akzeptiert.)

Tauschen Sie die Anmeldedaten anschließend am regulären Token-Endpunkt gegen ein Token:

```bash
curl -X POST https://auth.example.com/connect/token \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials" \
  -d "client_id=admin-cli" \
  -d "client_secret=a-long-random-secret" \
  -d "scope=authagonal-admin"
```

```json
{ "access_token": "eyJhbGci...", "token_type": "Bearer", "expires_in": 1800, "scope": "authagonal-admin" }
```

Der Grant `client_credentials` prüft den angeforderten Scope gegen die `AllowedScopes` des Clients; da der angelegte Client `authagonal-admin` hält, wird das Token ausgestellt. Verwenden Sie es bei jedem Admin-Aufruf als `Authorization: Bearer {access_token}`:

```bash
curl https://auth.example.com/api/v1/clients -H "Authorization: Bearer eyJhbGci..."
```

Bewahren Sie das Secret des angelegten Clients im Secret Store Ihres Deployments auf; es zu rotieren bedeutet eine Konfigurationsänderung plus Neustart.

## Benutzer {#users}

### Benutzer abrufen {#get-user}

```
GET /api/v1/profile/{userId}
```

Liefert das Profil sowie das, was eine Support-Konsole zur Diagnose eines Anmeldeproblems braucht:
`emailConfirmed`, `isActive`, `lockoutEnd`, `accessFailedCount`, `roles`, die verknüpften
`externalLogins` und `hasPassword` (nur ob eines vorhanden ist, niemals den Hash). Letzteres macht den Unterschied
zwischen „Die Person hat ihr Passwort vergessen“ und „Die Person hatte nie eines, sie meldet sich per SSO an“,
und das sind gegensätzliche Ratschläge.

Liefert die Benutzerdetails einschließlich der Verknüpfungen zu externen Anmeldungen. `phone` kommt zusammen mit `phoneNumberConfirmed`, ob die Telefonnummer bestätigt ist (von der [Duende-Migration](migration) aus der Spalte `PhoneNumberConfirmed` einer Quelle übernommen; bei jedem anderen Benutzer `false`). Es ist kein Claim in Tokens oder Userinfo: `phone_number_verified` wird nicht ausgegeben.

### Existiert der Benutzer? {#user-exists}

```
GET /api/v1/profile/{userId}/exists
```

Liefert `204`, wenn der Benutzer existiert, andernfalls `404` (eine günstige Existenzprüfung ohne Body).

### Benutzer registrieren {#register-user}

```
POST /api/v1/profile/
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Legt einen Benutzer an und sendet eine Bestätigungs-E-Mail. Liefert `409 user_exists`, wenn die E-Mail-Adresse bereits vergeben ist.

Optionale, nur Administratoren vorbehaltene Felder: `userId` (vom Aufrufer vorgegebene ID, `409 user_id_in_use` bei einer Kollision), `emailConfirmed` (den Benutzer bereits bestätigt anlegen, ohne Bestätigungs-E-Mail), `companyName`, `organizationId`, `phone`, `locale` und `customAttributes` (eine String-Map, die am Benutzer gespeichert und an Provisionierungsziele weitergereicht wird).

`skipProvisioning: true` legt die Identität an, ohne die Provisionierung auszuführen. Das ist für eine Anwendung
aus erster Hand gedacht, die SELBST ein Provisionierungsziel ist und bereits mitten in der Einrichtung dieses Benutzers steckt:
Sie ruft hier auf, um die Identität ausstellen zu lassen, nicht um zu einem Benutzer zurückgerufen zu werden, den sie gerade
anlegt. Ohne diese Option erhält die Anwendung ihren eigenen Try-Aufruf für einen halb angelegten Benutzer, der nur die
Attribute trägt, die den Hin- und Rückweg überstanden haben, und provisioniert den Benutzer, falls sie sich davon erholt, am Ende doppelt.

### Benutzer aktualisieren {#update-user}

```
PUT /api/v1/profile/
Content-Type: application/json

{
  "userId": "user-id",
  "firstName": "Jane",
  "lastName": "Smith",
  "organizationId": "new-org-id"
}
```

`userId` ist erforderlich; jedes andere Feld ist optional, und nur übergebene Felder werden aktualisiert. Die Antwort enthält `phone` und `phoneNumberConfirmed` neben den übrigen Profilfeldern des Benutzers.

`isActive` deaktiviert oder reaktiviert das Konto. `emailConfirmed` (auch als `emailVerified`
akzeptiert) markiert die Adresse als bestätigt, ohne eine Bestätigungsmail zu senden, für den Fall, dass der Besitz
auf anderem Weg nachgewiesen wurde. Es öffnet auch ein Konto, dessen [Adresse ein Verzeichnis geändert hat](scim#a-change-of-address),
und behält seine Anmeldemethoden, auch wo das Konto schon als bestätigt gilt.
Ein solches Konto wird nur durch eine
Anfrage bestätigt, die die zu bestätigende Adresse in `email` nennt: Ohne dieses Feld oder mit einer anderen Adresse als der des Kontos lautet die
Antwort `409 confirmed_email_required`, und nichts in der Anfrage wird angewendet. `email` wird für nichts anderes gelesen und
ändert die Adresse nie.

Eine Änderung von `organizationId` oder eine Deaktivierung löst Folgendes aus:
- Rotation des SecurityStamp (macht alle Cookie-Sitzungen innerhalb von 30 Minuten ungültig)
- Widerruf aller Refresh Tokens

Eine Sperre, die erst bei der nächsten Anmeldung wirkt, ist keine Sperre; deshalb widerruft eine Deaktivierung, statt
auf den Ablauf zu warten.

### Benutzer suchen {#search-users}

```
GET /api/v1/profile/search?q=jane&maxResults=20
```

Präfixsuche über die Indizes für E-Mail-Adresse und Namen. Liefert `{ "users": [ ... ] }`. Jeder Benutzer enthält `phone` und `phoneNumberConfirmed`, ebenso wie die Benutzer aus [Benutzer per E-Mail abrufen](#get-user-by-email) und [Benutzer auflisten](#list-users).

### Benutzer per E-Mail abrufen {#get-user-by-email}

```
GET /api/v1/profile/by-email?email=jane@example.com
```

Exakte Abfrage, im Unterschied zur Suche, die ein Präfixabgleich ist und mehrere Personen liefern kann. Ein Aufrufer,
der „diese Adresse“ zu „diesem Konto“ auflöst, will genau eine Antwort oder keine. `404`, wenn es keinen solchen Benutzer gibt.

### Benutzer auflisten {#list-users}

```
GET /api/v1/profile?organizationId=&count=100&continuationToken=
```

Cursorbasiert paginierte Verzeichnisauflistung; übergeben Sie das zurückgegebene `continuationToken` für die nächste Seite zurück und
hören Sie auf, wenn es null ist. Cursor statt Offsets, weil der Store per Token paginiert: Ein Offset würde bei jeder Seite
erneut von vorn scannen. Jeder Benutzer auf der Seite enthält `phone` und `phoneNumberConfirmed`.

### Welche Benutzer existieren {#which-users-exist}

```
POST /api/v1/profile/exists
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Liefert die Teilmenge, die existiert, sowie `truncated: true`, wenn die Anfrage die Obergrenze von 500 IDs überschritten hat. So erfährt
ein Aufrufer, dass sein Stapel gekürzt wurde, statt stillschweigend eine Antwort zu 500 von 600 zu erhalten. Gedacht zum
Abgleich einer ID-Menge mit der eines anderen Systems.

### MFA-Status für viele Benutzer {#mfa-status-for-many-users}

```
POST /api/v1/profile/mfa-status
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Liefert `{ "statuses": { "a": true, "b": false }, "truncated": false }`: `true` bedeutet, dass der Benutzer mindestens einen MFA-Berechtigungsnachweis hat; eine noch offene Einrichtung zählt nicht. Begrenzt auf 500 IDs; `truncated: true` zeigt an, dass die Anfrage gekürzt wurde. Gedacht für Kennzeichnungen wie „nutzt MFA“ in einer Verzeichnisansicht.

### Ein Passwort setzen {#set-a-password}

```
POST /api/v1/profile/{userId}/set-password
Content-Type: application/json

{ "password": "N3w!Password" }
```

Der Support-Weg für jemanden, der aus einem Konto ausgesperrt ist, dessen Adresse ihn nicht mehr erreicht. Unterliegt
der Passwortrichtlinie. Widerruft jedes Refresh Token und rotiert den Security Stamp: Eine Passwortänderung, die die alten
Sitzungen weiterlaufen lässt, hat nicht geändert, wer als diese Person handeln kann. Eine [Adresse, die ein Verzeichnis geändert hat](scim#a-change-of-address),
weist es nicht nach: Ein solches Konto bleibt geschlossen, bis die Adresse nachgewiesen ist.

### Einen Benutzer entsperren {#unlock-a-user}

```
POST /api/v1/profile/{userId}/unlock
```

Hebt die Sperre auf und setzt den Zähler fehlgeschlagener Versuche zurück, sodass die Person jetzt wieder hineinkommt und nicht erst,
wenn die Sperre irgendwann abläuft.

Passwort setzen, Entsperren und Aktualisieren: Eine Änderung, die auf einen anderen Schreibvorgang am Konto trifft, wird auf dem dann vorliegenden Konto erneut vorgenommen und antwortet mit `409` `concurrent_update`, wenn sich das Konto fortlaufend ändert. Ein Organisationswechsel oder eine Deaktivierung, die so beantwortet wird, hat die Refresh-Tokens bereits widerrufen. Ebenso hat ein so beantwortetes Passwortsetzen die Links zum Zurücksetzen des Passworts bereits beendet: Es beendet sie vor dem Schreiben, damit ein währenddessen aufgerufener Link das Passwort nicht ersetzen kann. Ein Feld, das mit dem Wert gesendet wird, den das Konto beim Lesen durch die Anfrage hatte, bleibt so, wie der andere Schreibvorgang es gesetzt hat, und ein `emailConfirmed: true` für eine Adresse, von der das Konto inzwischen wegverlegt wurde, wird nicht angewendet (hat ein Verzeichnis sie verlegt, lautet die Antwort `409 confirmed_email_required`).

### Benutzer löschen {#delete-user}

```
DELETE /api/v1/profile/{userId}
```

Löscht den Benutzer, widerruft alle Grants und deprovisioniert ihn aus allen nachgelagerten Anwendungen (nach bestem Bemühen).

### E-Mail-Adresse bestätigen {#confirm-email}

```
POST /api/v1/profile/confirm-email?token={token}
```

Markiert die Adresse als bestätigt, mit dem Token einer Bestätigungsmail. Es öffnet auch ein Konto, dessen [Adresse ein Verzeichnis geändert hat](scim#a-change-of-address), und behält seine Anmeldemethoden.

### Bestätigungs-E-Mail senden {#send-verification-email}

```
POST /api/v1/profile/{userId}/send-verification-email
```

Verschickt den Link, der die Adresse bestätigt; `400 already_confirmed`, wo sie schon bestätigt ist. Der Link geht an das öffentliche `/api/auth/confirm-email`; ihm zu folgen öffnet deshalb kein Konto, dessen [Adresse ein Verzeichnis geändert hat](scim#a-change-of-address).

### Externe Identität verknüpfen {#link-external-identity}

```
POST /api/v1/profile/{userId}/identities
Content-Type: application/json

{
  "provider": "saml:acme-azure",
  "providerKey": "external-user-id",
  "displayName": "Acme Corp Azure AD"
}
```

### Verknüpfung einer externen Identität aufheben {#unlink-external-identity}

```
DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
```

Kodieren Sie `provider` und `externalUserId` für die URL: Ein Wert mit `/` wird mit `%2F` gesendet, einer, der die Zeichen `%2F` selbst enthält, mit `%252F`. Nur eine Verknüpfung, die diesen Benutzer nennt, wird entfernt; die Antwort ist `204`, ob eine vorhanden war oder nicht.

### Organisationen eines Benutzers auflisten {#list-a-users-organizations}

```
GET /api/v1/profile/{userId}/organizations
```

Liefert `{ "items": [ { "organizationId", "slug", "name", "status", "roles", "groupRoles" } ] }`: jede Organisation, in der der Benutzer eine Mitgliedschaft hat, unabhängig vom Status, außer `removed`. `groupRoles`, die Rollen, die die [SCIM-Gruppen](scim#groups) des Benutzers geben, wird weggelassen, wenn es leer ist. Eine Mitgliedschaft, deren Organisation nicht mehr existiert, wird übersprungen.

### Benutzer einladen {#invite-user}

```
POST /api/v1/profile/invite
Content-Type: application/json

{
  "email": "ada@acme.com",
  "firstName": "Ada",
  "lastName": "Lovelace",
  "locale": "en",
  "organizationId": "org_0123456789abcdef0123456789abcdef",
  "organizationRoles": ["Auditor"]
}
```

Nur `email` ist erforderlich. Legt das Konto an (unbestätigt, ohne verwendbares Passwort) und versendet per E-Mail einen einmal verwendbaren, 7 Tage gültigen Link zu `/accept-invite`. Mit `organizationId` (die ID der Organisation, nicht ihr Slug) gilt die Einladung für diese Organisation: Es wird eine `invited`-Mitgliedschaft mit `organizationRoles` geschrieben, die `active` wird, sobald die eingeladene Person ein Passwort festlegt. Die E-Mail wird im ersten `Accept-Language` Ihrer Anfrage verfasst, das die Bibliothek mitbringt, sonst in `locale`, sonst auf Englisch. Siehe [Organisationen](organizations#inviting-people).

Liefert `200` mit `{ "userId": "...", "email": "ada@acme.com" }` (die Adresse in Kleinbuchstaben). Ein Fehler ist `{ "error", "error_description" }`:

| Status | `error` | Wann |
|---|---|---|
| 400 | `email_required` | `email` fehlt oder ist leer |
| 400 | `invalid_email` | `email` ist keine verwendbare Adresse |
| 400 | `invalid_role` | eine Organisationsrolle beginnt mit `tenant:` oder `platform:` |
| 404 | `organization_not_found` | `organizationId` bezeichnet keine Organisation |
| 409 | `user_already_exists` | die Adresse hat bereits ein Konto |

### Einladung erneut senden {#resend-invite}

```
POST /api/v1/profile/{userId}/resend-invite
```

Erzeugt einen neuen Link und sendet ihn. Liefert `200` mit `{ "sent": true }`. `404 user_not_found` bei einem unbekannten Benutzer, `400 already_accepted`, sobald die Adresse bestätigt ist (verwenden Sie eine Passwortzurücksetzung; deren E-Mail geht nur an ein Konto, das ein Passwort hat), und `502 invite_email_failed`, wenn die E-Mail nicht gesendet werden kann. Solange ein [Wechsel der Adresse](scim#a-change-of-address) durch ein Verzeichnis nicht nachgewiesen ist, gibt es kein `already_accepted`, ob bestätigt oder nicht: Was das Konto hatte, wird entfernt, und der Link wird an die neue Adresse geschickt. Wo sich unter dieser Adresse kein Passwort anmelden kann, weil ihre Domain an eine Unternehmensverbindung geleitet wird oder eine [Anmelderegel](organizations#sign-in-rules) das Passwort ausschließt, lautet die Antwort stattdessen `409 address_confirmation_required`, und nichts wird entfernt: [Bestätigen Sie die Adresse](scim#what-an-administrator-can-do) (`PUT /api/v1/profile` mit `emailConfirmed: true` und dieser Adresse als `email`). Dieselbe Antwort bekommt jedes noch nicht bestätigte Konto, wo eine Anmelderegel für die Domain seiner Adresse das Passwort ausschließt: Nichts wird entfernt, und nichts wird verschickt. Wo eine Unternehmensanmeldung für dieselbe Person bereits ein zweites Konto angelegt hat, führen Sie die beiden zusammen. Nehmen Sie den `provider` und den `providerKey`, die das zweite Konto in `externalLogins` aufführt, fügen Sie sie dem ersten Konto mit [Externe Identität verknüpfen](#link-external-identity) hinzu und bestätigen Sie die Adresse des ersten Kontos, falls sie noch nicht nachgewiesen ist. Die Unternehmensanmeldung öffnet dann das erste Konto, und das zweite Konto kann gelöscht werden. Wurde die Adresse nie bestätigt und auf dem Konto für seine jetzige Adresse keine Annahme vermerkt, werden zuerst das Passwort, externe Anmeldungen, zweite Faktoren, Sitzungen sowie Grants des Kontos entfernt, mit Ausnahme der bereits verschickten Passwort- und Einladungslinks. Ein noch unbestätigtes Konto aus einem früheren Release hat keinen solchen Vermerk, sofern nicht seit dem Upgrade eine Anmeldung über eine vertrauenswürdige Verbindung einen angelegt hat; bis dahin gilt das auch für eines, das unter v0.32.0 eine Einladung nur durch Anmeldung über eine Verbindung angenommen hat: Erneutes Senden beginnt es von vorn, und die Person nimmt erneut aus der E-Mail an. Siehe [Organisationen](organizations).

## MFA-Verwaltung {#mfa-management}

### MFA-Status abrufen {#get-mfa-status}

```
GET /api/v1/profile/{userId}/mfa
```

Liefert den MFA-Status und die eingerichteten Methoden eines Benutzers.

### Gesamte MFA zurücksetzen {#reset-all-mfa}

```
DELETE /api/v1/profile/{userId}/mfa
```

Entfernt alle MFA-Berechtigungsnachweise und setzt `MfaEnabled=false`. Der Benutzer muss MFA, falls erforderlich, erneut einrichten.

### Einen bestimmten MFA-Berechtigungsnachweis entfernen {#remove-specific-mfa-credential}

```
DELETE /api/v1/profile/{userId}/mfa/{credentialId}
```

Entfernt einen bestimmten MFA-Berechtigungsnachweis (z. B. einen verlorenen Authenticator). Wird die letzte primäre Methode entfernt, wird MFA deaktiviert.

## SSO-Provider {#sso-providers}

### SAML-Provider {#saml-providers}

```
POST   /api/v1/saml/connections                    # Create
GET    /api/v1/saml/connections/{connectionId}     # Get one
PUT    /api/v1/saml/connections/{connectionId}     # Update (partial: only supplied fields change)
DELETE /api/v1/saml/connections/{connectionId}     # Delete
```

Das Anlegen erfordert `connectionName`, `entityId` und **genau eines von** `metadataLocation` (einer Metadaten-URL) oder `metadataXml` (eingefügten IdP-Metadaten für IdPs ohne Metadaten-URL; sie werden beim Speichern per Parsing validiert und verdichtet). Optional: `nameIdFormat` (weglassen für den Standard emailAddress, `"none"`, um NameIDPolicy wegzulassen, empfohlen für ADFS, oder eine URN eines NameID-Formats), `signAuthnRequests`, `iconUrl`, `allowedDomains`, `disableJitProvisioning`, `organizationId`, `allowUnstatedAuthTime` (Standard `false`, auch beim Aktualisieren akzeptiert, siehe [ein Anbieter, der nicht angibt, wann er den Benutzer authentifiziert hat](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user)). Jede Verbindung erhält ein vom Server erzeugtes SP-Schlüsselpaar; es wird von der API nie zurückgegeben. Einzelheiten unter [SAML](saml).

`organizationId` beschränkt die Verbindung auf eine [Organisation](organizations): Sie wird nur angeboten, wenn diese Organisation ausgewählt ist, ihre `allowedDomains` werden nur innerhalb dieser Organisation abgeglichen (und *nicht* in den mandantenweiten SSO-Domain-Index geschrieben), und jeder, der sich darüber anmeldet, wird Mitglied dieser Organisation. Weggelassen oder `null` = eine Verbindung auf Mandantenebene. Eine nicht existierende Organisation ergibt `400 unknown_organization`. Beim Aktualisieren lässt `null` (fehlendes Feld) die Zuordnung unverändert, `""` setzt die Verbindung auf die Mandantenebene zurück, und beide Richtungen schreiben den Domain-Index entsprechend um. Siehe [Organisationsbezogene Verbindungen](self-service-sso#organisation-scoped-connections).

### OIDC-Provider {#oidc-providers}

```
POST   /api/v1/oidc/connections                    # Create
GET    /api/v1/oidc/connections/{connectionId}     # Get one
PUT    /api/v1/oidc/connections/{connectionId}     # Update allowUnstatedAuthTime
DELETE /api/v1/oidc/connections/{connectionId}     # Delete
```

Das Anlegen erfordert `connectionName`, `metadataLocation`, `clientId`, `clientSecret`, `redirectUrl`. Optional: `iconUrl`, `allowedDomains`, `passthroughParams`, `organizationId` (gleiche Bedeutung wie bei einer SAML-Verbindung, siehe oben), `allowUnstatedAuthTime` (Standard `false`). Das Client-Secret wird im Ruhezustand geschützt und nie zurückgegeben. Die Route zum Aktualisieren nimmt nur `allowUnstatedAuthTime` an: Ein unbekanntes Feld wird ignoriert, wie bei der SAML-Route zum Aktualisieren, und ein weggelassenes Feld bleibt unverändert. Siehe [OIDC-Föderation](oidc-federation).

Eine SAML- oder OIDC-Verbindung **auf Mandantenebene** nimmt außerdem `registrationDomains` entgegen, eine Liste von E-Mail-Domains: Bei der Registrierung wird eine Adresse in einer davon (oder in einer Subdomain davon) mit `409 sso_required` und einer `redirectUrl`, die die Adresse als `loginHint` trägt, zu dieser Verbindung geleitet. So wird eine Vorgabe wie `["acme.com", "acme.co.uk"]` zur Konfiguration. Jeder Eintrag wird getrimmt, kleingeschrieben und dedupliziert und muss eine reine Domain sein (`400 invalid_domain`). Sie wird beim Anlegen gesetzt, beim Aktualisieren ersetzt, wenn sie angegeben ist (weggelassen lässt sie unverändert), und als `registrationDomains` zurückgelesen. Bei einer OIDC-Verbindung steht die Liste mit dem Anlegen fest: Ihre Update-Route nimmt nur `allowUnstatedAuthTime` an. Eine organisationseigene Verbindung kann keine tragen: `400 invalid_request`. Anders als `allowedDomains` lehnt sie nie eine Passwort-Anmeldung ab; siehe [Registrierungs-Domains](organizations#registration-domains).

### SSO-Domains {#sso-domains}

```
GET    /api/v1/sso/domains                 # List all
```

## Clients {#clients}

Verwalten Sie OAuth-Clients zur Laufzeit. Alle Routen erfordern die Richtlinie `IdentityAdmin` (den Admin-Scope).

```
GET    /api/v1/clients              # List all clients
GET    /api/v1/clients/{clientId}   # Get one client
POST   /api/v1/clients              # Create a client
PUT    /api/v1/clients/{clientId}   # Update a client
DELETE /api/v1/clients/{clientId}   # Delete a client
```

### Client anlegen / aktualisieren {#create--update-client}

```
POST /api/v1/clients
Content-Type: application/json

{
  "clientId": "my-app",
  "clientName": "My Application",
  "allowedGrantTypes": ["authorization_code"],
  "redirectUris": ["https://app.example.com/callback"],
  "allowedScopes": ["openid", "profile", "email"]
}
```

`POST` liefert `409`, wenn der Client bereits existiert. `PUT` aktualisiert einen bestehenden Client (`404`, wenn er nicht gefunden wird); beim Aktualisieren werden nur neu hinzugefügte Scopes auf eine Rechteausweitung geprüft.

Hinweise:

- **Secret-Hashes werden nie zurückgegeben.** `clientSecretHashes` wird aus jeder Antwort entfernt (Auflisten, Abrufen, Anlegen, Aktualisieren). Wird `clientSecretHashes` beim Aktualisieren weggelassen, bleibt das gespeicherte Secret erhalten; neue Hashes rotieren es.
- **Der Admin-Scope kann keinem Client gewährt werden.** Wird `AdminApi:Scope` (Standard `authagonal-admin`) in `allowedScopes` angefordert, ergibt das `403 forbidden_scope`. Kein Client darf den Admin-Scope halten, sonst könnte ein `client_credentials`-Client unbegrenzt Admin-Tokens ausstellen.
- Das Hinzufügen von Scopes, die der Aufrufer nicht vergeben darf, ergibt `403`.
- **`brandingSet`** nennt das [Branding-Set](#branding-sets), das die Anmeldeseiten des Clients tragen. Bei `PUT` bleibt der gespeicherte Wert erhalten, wenn das Feld weggelassen wird, und `null` oder `""` löscht ihn. Ein Name, der zu keinem Set gehört, wird mit `400 invalid_request` abgelehnt. Das wird nur geprüft, wenn der Request das Feld sendet; ein Client, dessen Set gelöscht wurde, lässt sich also weiterhin bearbeiten. Ein `PUT`, das den ganzen Datensatz zurücksendet, sendet auch das Feld.

## Scopes {#scopes}

Verwalten Sie eigene OAuth-Scopes zur Laufzeit. Das vollständige Scope-Modell beschreibt [OAuth-Scopes](scopes).

```
GET    /api/v1/scopes           # List all scopes
GET    /api/v1/scopes/{name}    # Get one scope
POST   /api/v1/scopes           # Create a scope
PUT    /api/v1/scopes/{name}    # Update a scope (only supplied fields change)
DELETE /api/v1/scopes/{name}    # Delete a scope
```

```
POST /api/v1/scopes
Content-Type: application/json

{
  "name": "billing.read",
  "displayName": "Billing, read-only",
  "description": "View invoices and payment history",
  "userClaims": ["billing_plan"]
}
```

Liefert beim Anlegen `201` (`409`, wenn der Scope bereits existiert), beim Abrufen und Aktualisieren das JSON des Scopes und beim Löschen `204`.

## Branding-Sets {#branding-sets}

Verwalten Sie [Branding-Sets](branding#branding-sets) zur Laufzeit. Alle Routen erfordern die Richtlinie `IdentityAdmin`. Eine Änderung zeigt sich auf der nächsten ausgelieferten Anmeldeseite.

```
GET    /api/v1/branding-sets           # List all sets
GET    /api/v1/branding-sets/{name}    # Get one set
POST   /api/v1/branding-sets           # Create a set
PUT    /api/v1/branding-sets/{name}    # Replace a set's branding
DELETE /api/v1/branding-sets/{name}    # Delete a set
```

```
POST /api/v1/branding-sets
Content-Type: application/json

{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" }
}
```

Ein Set kommt so zurück:

```json
{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" },
  "createdAt": "2026-01-15T09:30:00+00:00",
  "updatedAt": "2026-01-15T09:30:00+00:00"
}
```

| Route | Erfolg | Fehler |
|---|---|---|
| `GET /` | `200` `{ "brandingSets": [ ... ] }` | |
| `GET /{name}` | `200`, das Set | `404` |
| `POST /` | `201`, das Set, mit einem `Location`-Header | `400 invalid_request`, `409 branding_set_exists` |
| `PUT /{name}` | `200`, das Set | `404`, `400 invalid_request` |
| `DELETE /{name}` | `204` | `404` |

- `name` besteht aus 1 bis 64 ASCII-Buchstaben, Ziffern, `-`, `_` und `.`, beginnt mit einem Buchstaben oder einer Ziffer, und Groß-/Kleinschreibung wird unterschieden.
- `branding` ist ein JSON-Objekt in der [Form von `branding.json`](branding#options). `PUT` nimmt `{ "branding": { ... } }` entgegen und ersetzt das ganze Dokument.
- `branding` umfasst höchstens 32.000 Zeichen JSON. Ein längeres ergibt `400 invalid_request`, und `error_description` nennt die Grenze.
- `400 invalid_request` steht für einen ungültigen Namen, ein `branding`, das kein Objekt ist, oder einen bekannten Schlüssel mit einem Wert der falschen Art; dann nennt `error_description` den Schlüssel. Andere Schlüssel werden gespeichert und haben keine Wirkung.
- Ein Set kann gelöscht werden, während Clients es nennen. Deren Seiten fallen auf das Branding des Mandanten zurück.
- Ein Host, der keinen `IBrandingSetStore` registriert, antwortet auf allen fünf Routen mit `501 not_supported` und lehnt das `brandingSet` eines Clients mit `400 invalid_request` ab.

## Provisionierungs-Apps {#provisioning-apps}

Verwalten Sie nachgelagerte Provisionierungsziele zur Laufzeit. Alle Routen erfordern die Richtlinie `IdentityAdmin`.

```
GET    /api/v1/provisioning/apps               # List apps (also returns the configured limit)
POST   /api/v1/provisioning/apps               # Create an app
PUT    /api/v1/provisioning/apps/{appId}       # Update an app
DELETE /api/v1/provisioning/apps/{appId}       # Delete an app
POST   /api/v1/provisioning/apps/{appId}/test  # Send a test /try call to the app's callback
```

### Provisionierungs-App anlegen / aktualisieren {#create--update-provisioning-app}

```
POST /api/v1/provisioning/apps
Content-Type: application/json

{
  "name": "Backend",
  "callbackUrl": "https://api.example.com/provisioning",
  "apiKey": "secret-api-key",
  "tryTimeoutSeconds": 30,
  "receiveGroups": false
}
```

- `name` und `callbackUrl` sind erforderlich; `callbackUrl` muss eine absolute `http(s)`-URL sein.
- `tryTimeoutSeconds` wird auf den Bereich 5–300 begrenzt.
- `receiveGroups` sendet der App [Gruppen-Callbacks](provisioning#group-callbacks). Standard `false`; eine Aktualisierung, die es weglässt, lässt es unverändert. Jede aufgelistete App zeigt den Wert.
- **Der API-Schlüssel wird nie zurückgegeben.** Antworten enthalten statt des Schlüssels `hasApiKey` (einen booleschen Wert). Beim Aktualisieren lässt ein weggelassenes `apiKey` ihn unverändert, eine leere Zeichenkette löscht ihn, und ein Wert ersetzt ihn.
- Das Anlegen unterliegt einem konfigurierbaren Kontingent pro Deployment (`IProvisioningAppQuota`); bei Überschreitung wird `400 provisioning_app_limit` geliefert. Die Antwort der Auflistung enthält das aktuelle `limit`.

### Eine Provisionierungs-App testen {#test-a-provisioning-app}

```
POST /api/v1/provisioning/apps/{appId}/test
```

Sendet ein synthetisches `POST {callbackUrl}/try` mit einer Beispielnutzlast (und, falls gesetzt, dem API-Schlüssel der Anwendung als Bearer Token) und liefert `{ success, statusCode, body }`, damit Sie die Verbindung über die Admin-Oberfläche prüfen können.

## Rollen {#roles}

### Rollen auflisten {#list-roles}

```
GET /api/v1/roles
```

### Rolle abrufen {#get-role}

```
GET /api/v1/roles/{roleId}
```

### Rolle anlegen {#create-role}

```
POST /api/v1/roles
Content-Type: application/json

{
  "name": "admin",
  "description": "Administrator role"
}
```

### Rolle aktualisieren {#update-role}

```
PUT /api/v1/roles/{roleId}
Content-Type: application/json

{
  "name": "admin",
  "description": "Updated description"
}
```

### Rolle löschen {#delete-role}

```
DELETE /api/v1/roles/{roleId}
```

### Einem Benutzer eine Rolle zuweisen {#assign-role-to-user}

```
POST /api/v1/roles/assign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

Die Zuweisung erfolgt über den **Rollennamen**, nicht über die Rollen-ID. Liefert die aktualisierte Rollenliste des Benutzers.

### Einem Benutzer eine Rolle entziehen {#unassign-role-from-user}

```
POST /api/v1/roles/unassign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

### Rollen eines Benutzers abrufen {#get-users-roles}

```
GET /api/v1/roles/user/{userId}
```

### Benutzer einer Rolle {#users-in-a-role}

```
GET /api/v1/roles/{roleName}/users?maxResults=200
```

Die Umkehrung des Obigen (wer diese Rolle innehat), beantwortet aus einem Index der Rollenmitgliedschaften statt
durch Lesen jedes Benutzers. Liefert `{ "roleName": "...", "members": [ { "userId", "email", "firstName",
"lastName", "roles" } ] }`; jedes Mitglied trägt seinen vollständigen Rollensatz, weil eine Konsole, die eine
Rolle auflistet, fast immer auch zeigen will, was ihre Mitglieder sonst noch haben.

`404 role_not_found` für eine Rolle, die nicht existiert, statt einer leeren Liste: „Niemand hat diese Rolle inne“
und „Sie haben den Rollennamen falsch geschrieben“ sind unterschiedliche Probleme. `501 not_supported`, wenn der konfigurierte
Store die Rollenmitgliedschaft nicht indiziert, aus demselben Grund: Eine leere Mitgliederliste würde sich lesen wie
„niemand administriert das“.

Konten, die vor Einführung des Index geschrieben wurden, sind für ihn unsichtbar, bis sie neu indiziert werden
(`IUserStore.ReindexUserAsync`, das die Mitgliedschaften eines Benutzers per Upsert schreibt, ohne welche zu entfernen).

## Organisationen {#organizations}

Organisationen, ihre Mitglieder und ihre E-Mail-Domains (was sie bedeuten, steht unter [Organisationen](organizations)). Fehler werden als `{ "error": "<code>", "error_description": "..." }` geliefert, mit dem Status `400` (ungültige Eingabe), `404` (nicht gefunden) oder `409` (Konflikt).

Listen sind mit `?cursor={cursor}&limit={limit}` paginiert: `limit` wird auf 1..200 begrenzt (Standard 50), und die Antwort ist `{ "items": [...], "nextCursor": "..." }`, auf der letzten Seite mit `nextCursor` gleich null. Geben Sie `nextCursor` unverändert zurück; ein Cursor, den die Liste nicht ausgegeben hat, ergibt `400 invalid_cursor`.

Eine Organisation ist `{ "id", "slug", "name", "brandingJson", "metadata", "enabled", "requireMembershipForTokens", "allowAutoMembership", "createdAt", "updatedAt", "domains", "signInRules" }`. `signInRules` ist die [Anmelderegel](#sign-in-rules) der Organisation, `null`, wenn es keine gibt; sie ändert sich nur über diese Routen, nie über eine Aktualisierung. `domainsCheckedAt`, der Zeitpunkt, zu dem die [erneute Prüfung](organizations#re-checking-a-verified-domain) zuletzt die fehlerfreien Domains ohne eigenes Datum gemeinsam abgefragt hat, fehlt, bis die erneute Prüfung ihn gesetzt hat; eine Aktualisierung kann ihn nicht ändern. Eine Domain, deren Prüfung in dem Lauf, der ihn gesetzt hat, nicht abgeschlossen wurde, hat ein eigenes `lastConfirmedAt`, sofern die Zeile der Organisation dafür Platz hatte. `scim`, die [SCIM-Einstellungen](#scim-settings) der Organisation, wird weggelassen, wenn es keine gibt, und ändert sich ebenfalls nur über eigene Routen.

### Organisationen auflisten {#list-organizations}

```
GET /api/v1/organizations?cursor={cursor}&limit={limit}
```

`200`, nach ID sortiert. `400 invalid_cursor`.

### Organisation anlegen {#create-organization}

```
POST /api/v1/organizations
Content-Type: application/json

{
  "slug": "acme",
  "name": "Acme Corp",
  "brandingJson": "{\"appName\":\"Acme\",\"primaryColor\":\"#1a56db\"}",
  "enabled": true,
  "requireMembershipForTokens": true,
  "allowAutoMembership": false,
  "metadata": { "plan": "enterprise" }
}
```

`slug` und `name` sind erforderlich; alles andere ist optional und behält bei Weglassen den eigenen Standardwert der Organisation. `brandingJson` ist eine Zeichenkette, die ein JSON-Objekt enthält. Liefert `201` mit einem `Location`-Header und der Organisation; ihre `id` ist `org_` gefolgt von 32 Hexadezimalziffern.

| Status | `error` | Wann |
|---|---|---|
| 400 | `slug_required` | `slug` fehlt oder ist leer |
| 400 | `slug_invalid` | `slug` besteht nicht aus 1 bis 64 Kleinbuchstaben, Ziffern und inneren Bindestrichen |
| 400 | `name_required` | `name` fehlt oder ist leer |
| 400 | `invalid_branding_json` | `brandingJson` ist kein JSON-Objekt |
| 400 | `organization_too_large` | die Organisation mit ihrem Branding und ihren Metadaten ist größer, als der Speicheranbieter fasst; es wird nichts angelegt |
| 409 | `slug_taken` | eine andere Organisation hält den Wert als Slug oder als ID, auch bei gleichzeitigem Anlegen |

### Organisation abrufen {#get-organization}

```
GET /api/v1/organizations/{idOrSlug}
```

`200`, gesucht zuerst nach ID, dann nach Slug. `404 organization_not_found`.

### Organisation aktualisieren {#update-organization}

```
PUT /api/v1/organizations/{id}
Content-Type: application/json

{ "name": "Acme Corporation", "enabled": true }
```

Jedes Feld ist optional und ändert nur sich selbst: `name`, `brandingJson`, `enabled`, `requireMembershipForTokens`, `allowAutoMembership` und `metadata` (wird vollständig ersetzt; `{}` entfernt jeden Schlüssel außer `legacyOrganizationId`, den das Backfill setzt und der jede Ersetzung übersteht). `slug` wird nur akzeptiert, um abgelehnt zu werden, wenn er abweicht. Liefert `200` mit der Organisation. `404 organization_not_found`, `400 slug_immutable`, `400 invalid_branding_json`, `400 organization_too_large` (die Organisation bleibt unverändert).

### Organisation löschen {#delete-organization}

```
DELETE /api/v1/organizations/{id}
```

Löscht zuerst alle Mitgliedschaften, dann die Organisation. Das Löschen einer Organisation löscht auch ihre SCIM-Gruppen `organization:{orgId}` und widerruft ihre organisationsbezogenen SCIM-Tokens. `204`; `404 organization_not_found`.

### Mitglieder auflisten {#list-members}

```
GET /api/v1/organizations/{id}/members?cursor={cursor}&limit={limit}
```

Eine Seite, nach Benutzer-ID sortiert, mit `{ "organizationId", "userId", "email", "name", "status", "roles", "groupRoles", "scim", "createdAt", "updatedAt" }`; `email` und `name` stammen aus dem Benutzerdatensatz und sind null, wenn er nicht mehr existiert. `roles` sind die Rollen, die diese API setzt. `groupRoles` sind die, die die [SCIM-Gruppen](scim#groups) des Mitglieds geben; wird weggelassen, wenn leer. `scim` ist `{ "userName", "refusedUserName", "externalId", "createdAccount", "roleNames", "turnedOff" }`, so wie das [Verzeichnis](scim#members) der Organisation das Mitglied nennt; wird weggelassen, wenn SCIM die Mitgliedschaft nie verknüpft hat. Darin werden `userName`, `refusedUserName`, `externalId` und `roleNames` weggelassen, wenn sie nicht gesetzt sind, und `turnedOff`, wenn es false ist. `turnedOff` ist true, wenn das Verzeichnis `active: false` für jemanden gesendet hat, der nie Mitglied war und den es nicht hätte aufnehmen können. `404 organization_not_found`, `400 invalid_cursor`. Eine Mitgliedschaft mit dem Status [`removed`](organizations#granting-membership) wird nicht aufgeführt und kann nicht geändert werden (`404 membership_not_found`). Das Hinzufügen der Person ersetzt sie, und ihr [Entfernen](#remove-member) leert die `organizationId` des Kontos, wenn sie diese Organisation nennt.

### Mitglied hinzufügen {#add-member}

```
POST /api/v1/organizations/{id}/members
Content-Type: application/json

{ "userId": "user-id", "status": "active", "roles": ["Auditor"] }
```

Bezeichnet einen vorhandenen Benutzer über `userId` (wird zuerst geprüft) oder `email`. `status` ist `invited`, `active` (Standard) oder `suspended`; `roles` ist optional. Liefert `201` mit einem `Location`-Header und der Mitgliedschaft. Eine Rolle ist ein beliebiger Name, den der Host verwendet, etwa `Member`, `Administrator` oder `AccountOwner`; sie gelangt in den Claim `roles` des Mitglieds und besteht die Prüfung eines rollengebundenen Scopes an `/connect/authorize` (siehe [Rollengebundene Scopes bei der Autorisierung](organizations#role-gated-scopes-at-authorize)).

| Status | `error` | Wann |
|---|---|---|
| 404 | `organization_not_found` | keine solche Organisation |
| 404 | `user_not_found` | weder `userId` noch `email` bezeichnet einen Benutzer |
| 409 | `membership_exists` | der Benutzer ist bereits Mitglied |
| 409 | `membership_changed` | die Mitgliedschaft wurde während des Schreibens geändert oder entfernt, und es gibt keine; senden Sie die Anfrage erneut |
| 400 | `invalid_role` | eine Rolle beginnt mit `tenant:` oder `platform:` |
| 400 | `invalid_status` | `status` ist keiner der drei Werte |

### Mitglied aktualisieren {#update-member}

```
PUT /api/v1/organizations/{id}/members/{userId}
Content-Type: application/json

{ "status": "suspended", "roles": [] }
```

Beide Felder sind optional. Liefert `200` mit der Mitgliedschaft. `404 membership_not_found`, `400 invalid_status`, `400 invalid_role`, `409 membership_changed` (die Mitgliedschaft hat sich fortlaufend geändert, während diese Aktualisierung geschrieben wurde; senden Sie sie erneut). Eine Änderung allein der Rollen löst `organization.member.roles_changed` aus, und eine Statusänderung löst `organization.member.invited`, `organization.member.joined` oder `organization.member.suspended` aus, sofern Ereignisse aktiviert sind.

### Mitglied entfernen {#remove-member}

```
DELETE /api/v1/organizations/{id}/members/{userId}
```

`204`; `404 membership_not_found`. Der Benutzer wird außerdem aus den SCIM-Gruppen der Organisation entfernt; es wird kein [Gruppen-Callback](provisioning#group-callbacks) gesendet.

### Domain hinzufügen {#add-domain}

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com" }
```

Beansprucht die Domain, unverifiziert. Die Domain wird zuvor in Kleinbuchstaben umgewandelt und von Leerzeichen befreit und muss ein einfacher Name wie `acme.com` sein. Liefert `201` mit einem `Location`-Header und `{ "domain", "verified", "verifiedAt", "createdAt", "lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt", "recordName", "recordValue" }`; veröffentlichen Sie unter `recordName` einen TXT-Eintrag mit dem Wert `recordValue` (siehe [Domain-Verifizierung](organizations#domain-verification)).

Um die Domain sofort und ohne DNS-Nachweis als verifiziert einzutragen (ein Host, der einen eigenen Nachweis hat oder verifizierte Domains aus einem anderen System übernimmt), fügen Sie `"verified": true` hinzu:

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com", "verified": true }
```

`VerifiedAt` wird sofort gesetzt, bei einem neuen Anspruch und bei einem bestehenden unverifizierten, der sonst `409 domain_exists` ergibt; eine bereits verifizierte Domain wird unverändert zurückgegeben. Die Antwort hat dieselbe `201`-Form, mit `verified: true`. Die Domain einer anderen Organisation bleibt `409 domain_taken`, und ohne das Flag bleibt ein Anspruch unverifiziert. Die Audit-Zeile ist `organization.domain_added` (neuer Anspruch) oder `organization.domain_verified` (bestehender Anspruch); ihr Detail endet auf `proof=none`. Ein so erfasster Anspruch behält kein Verifizierungstoken, sein `recordValue` ist daher eine leere Zeichenfolge: Es gibt keinen Eintrag zu veröffentlichen.

| Status | `error` | Wann |
|---|---|---|
| 404 | `organization_not_found` | keine solche Organisation |
| 400 | `domain_invalid` | kein einfacher Domainname |
| 409 | `domain_exists` | diese Organisation beansprucht sie bereits |
| 409 | `domain_taken` | eine andere Organisation beansprucht sie, verifiziert oder nicht |
| 400 | `organization_too_large` | die Organisation mit dieser Domain ist größer, als der Speicheranbieter fasst |

### Domain verifizieren {#verify-domain}

```
POST /api/v1/organizations/{id}/domains/{domain}/verify
```

Fragt den TXT-Eintrag ab. Liefert `200` mit der Domain (`verified: true`), auch wenn sie bereits verifiziert war; eine verfallene Domain wird erneut abgefragt und der Verfall aufgehoben. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`, `409 domain_taken` und `409 verification_failed`, wenn der Eintrag fehlt oder falsch ist; seine `error_description` nennt Name und Wert, die zu veröffentlichen sind, und was gefunden wurde. Mit `409 verification_failed` antwortet der Aufruf auch dann, wenn das Token des Anspruchs nicht mehr das abgefragte ist, etwa weil die Domain inzwischen entfernt und neu hinzugefügt wurde; wird die Organisation währenddessen deaktiviert oder gelöscht oder die Domain entfernt, bleibt es dabei.

### Domain entfernen {#remove-domain}

```
DELETE /api/v1/organizations/{id}/domains/{domain}
```

`204`. Die Mitglieder bleiben unberührt. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`.

### Organisationsereignisse auflisten {#list-organization-events}

```
GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}
```

Die aufgezeichneten [Organisationsereignisse](organizations#organization-events) der Organisation als Seite von Ereignissen, **neueste zuerst**: die Umkehrung der Reihenfolge, in der sie im Ereignis-Store festgeschrieben und zugestellt wurden, nie nach `occurredAt` oder `version` geordnet. Paginiert wie [Mitglieder auflisten](#list-members) (`limit` wird auf 1..200 begrenzt, Standard 50; die Antwort ist `{ "items": [...], "nextCursor": "..." }`, mit `nextCursor` null auf der letzten Seite) und mit derselben Admin-Autorisierung. Ein Element ist `{ "id", "type", "organizationId", "version", "occurredAt", "organization", "membership", "domain" }`, wobei `type` einer der zehn Ereignistypen ist (`organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified`, `organization.domain.removed`) und `organization`, `membership` und `domain` so gesetzt sind, wie der Typ es vorgibt. Zugestellte Ereignisse werden für `OrganizationEventOptions.Retention` aufbewahrt (standardmäßig 30 Tage); nicht zugestellte, bis sie zugestellt sind. Eine gelöschte Organisation liefert weiterhin ihre aufgezeichneten Ereignisse, zuerst (neueste zuerst) ihr Ereignis `organization.deleted`, bis sie bereinigt werden (ein zugestelltes Ereignis geht `Retention` nach seinem `occurredAt`); `organization_not_found` wird nur für eine Id ohne Organisation, ohne Cursor und ohne Ereignisse geliefert. `organization`, `membership` und `domain` sind `null`, wo der Typ keines setzt, und sie sind die gespeicherten Modelle in camelCase, genau wie die Senke des Hosts sie erhält, nicht die Antworttexte der Admin-API: Die `organization` eines Ereignisses trägt `displayName`, wo `GET /organizations/{id}` `name` liefert, und eine `domain` ist `{ "domain", "verificationToken", "createdAt", "verifiedAt" }`, wo die Domain der Admin-API `{ "domain", "verified", "verifiedAt", "createdAt", "recordName", "recordValue" }` ist.

| Status | `error` | Wann |
|---|---|---|
| 404 | `organization_not_found` | keine solche Organisation, kein Cursor in der Anfrage und keine aufgezeichneten Ereignisse für die Id |
| 404 | `organization_events_not_enabled` | Organisationsereignisse sind nicht aktiviert: Der Host hat `AddAuthagonalOrganizationEvents` nicht aufgerufen |
| 400 | `invalid_cursor` | ein Cursor, den die Auflistung nicht ausgestellt hat |

### Anmelderegeln {#sign-in-rules}

```
GET    /api/v1/organizations/{id}/sign-in-rules    # Show
PUT    /api/v1/organizations/{id}/sign-in-rules    # Set (replaces the whole rule)
DELETE /api/v1/organizations/{id}/sign-in-rules    # Clear
```

Welche Methoden die Mitglieder einer Organisation verwenden dürfen und aus welchen Entra-Mandanten und gehosteten Domains; was eine Regel bewirkt, steht unter [Anmelderegeln](organizations#sign-in-rules). Der Body von `PUT` und die Antwort auf `GET` und `PUT`:

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

`methods` listet `password`, `passkey` und Verbindungs-IDs (auf Mandantenebene oder eigene der Organisation); `tenantPins` ordnet eine Verbindungs-ID aus `methods` ihren Entra-Mandanten-IDs zu; `hostedDomainPins` listet Verbindungs-IDs aus `methods`. Beide Pins sind optional und standardmäßig leer. `PUT` trimmt jeden Wert, entfernt Wiederholungen und antwortet mit `200` und der gespeicherten Regel. `GET` antwortet mit `404 sign_in_rules_not_found`, solange die Organisation keine hat (das `GET` der Organisation selbst zeigt stattdessen `signInRules` als `null`), und `DELETE` antwortet mit `204` und ist idempotent. Jeder Schreibzugriff wird als `organization.sign_in_rules_set` oder `organization.sign_in_rules_cleared` auditiert und gilt sofort auf der Instanz, die ihn bearbeitet hat.

| Status | `error` | Wann |
|---|---|---|
| 404 | `organization_not_found` | keine solche Organisation |
| 400 | `invalid_sign_in_rules` | `PUT` hat keinen Body |
| 400 | `methods_required` | `methods` ist leer |
| 400 | `unknown_method` | eine Methode ist weder `password` noch `passkey` noch eine Verbindung, die diese Organisation verwenden darf |
| 400 | `invalid_pin` | ein Pin nennt eine Verbindung, die nicht in `methods` steht oder keine OIDC-Verbindung ist |
| 400 | `sign_in_rules_too_large` | die Regel braucht mehr als 30.000 Zeichen JSON |
| 400 | `invalid_tenant_id` | eine Mandanten-ID ist leer, oder eine Verbindung in `tenantPins` führt keine auf |

### SCIM-Einstellungen {#scim-settings}

```
GET    /api/v1/organizations/{id}/scim    # Show
PUT    /api/v1/organizations/{id}/scim    # Set (replaces all the settings)
DELETE /api/v1/organizations/{id}/scim    # Clear
```

Was das [SCIM-Verzeichnis](scim#organization-scoped-scim) einer Organisation braucht: ihre Mandanten bei [externen Issuern](scim#external-issuers) und ihre Rollennamen. Der Body von `PUT` und die Antwort auf `GET` und `PUT`:

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Jedes Feld ist optional, und eines, das nicht gesetzt ist, wird in der Antwort weggelassen. `issuer` ist der `Name` eines konfigurierten Issuers. `DELETE` antwortet mit `204` und ist idempotent. Eine Änderung gilt ab der nächsten SCIM-Anfrage auf jeder Instanz, und `PUT` und `DELETE` berechnen die Gruppenrollen der Mitglieder neu. Die Schreibvorgänge werden als `organization.scim_settings_set` und `organization.scim_settings_cleared` im Audit-Log protokolliert.

| Status | `error` | Wann |
|---|---|---|
| 404 | `organization_not_found` | keine solche Organisation |
| 404 | `scim_settings_not_found` | `GET`, und die Organisation hat keine Einstellungen |
| 400 | `invalid_scim_settings` | `PUT` hat keinen Body, oder einen leeren Namen in `roleMap` oder `groupRoles` |
| 400 | `unknown_issuer` | `issuer` ist kein konfigurierter Issuer |
| 400 | `invalid_tenant_id` | eine `tenantId` ist leer |
| 400 | `invalid_role` | eine Rolle ist leer |
| 400 | `role_reserved` | eine Rolle beginnt mit `tenant:` oder `platform:` |
| 400 | `scim_settings_too_large` | die Einstellungen umfassen mehr als 30.000 Zeichen JSON |
| 409 | `scim_tenant_taken` | eine andere Organisation hält den Mandanten dieses Issuers (ohne Beachtung der Groß- und Kleinschreibung verglichen) |

### Organisationen per Backfill anlegen {#backfill-organizations}

```
POST /api/v1/organizations/backfill
Content-Type: application/json

{ "dryRun": true }
```

Legt Organisationen und Mitgliedschaften aus der alten `OrganizationId` der Benutzer an. `dryRun` ist standardmäßig true, mit oder ohne Body, und dann wird nichts geschrieben. Liefert `200` mit `{ "dryRun", "organizationsCreated", "membershipsCreated", "usersSkipped", "organizations": [ { "legacyValue", "slug", "users" } ], "truncated" }`. Siehe [Backfill](organizations#backfill).

## SCIM-Tokens {#scim-tokens}

### Token erzeugen {#generate-token}

```
POST /api/v1/scim/tokens
Content-Type: application/json

{
  "clientId": "client-id",
  "description": "Entra provisioning",
  "expiresInDays": 365
}
```

`description` und `expiresInDays` sind optional (lassen Sie `expiresInDays` für ein Token ohne Ablaufdatum weg). Liefert das Rohtoken ein einziges Mal. Bewahren Sie es sicher auf; es lässt sich nicht erneut abrufen.

`organizationId` ist optional und kennzeichnet jeden Benutzer, den das Token anlegt (siehe [Organisationen](organizations#membership-from-a-scim-token)). Sie muss eine vorhandene Organisation bezeichnen: Andernfalls ergibt sich `400 unknown_organization`, und ein fehlerhaft geformter Wert ergibt `400 invalid_request`.

`"organizationScoped": true` beschränkt das Token auf diese Organisation: siehe [Organisationsbezogenes SCIM](scim#organization-scoped-scim). Ohne `organizationId` ergibt es `400 invalid_request`.

### Tokens auflisten {#list-tokens}

```
GET /api/v1/scim/tokens?clientId=client-id
```

Liefert die Metadaten der Tokens (ID, Erstellungsdatum) ohne den Rohwert des Tokens. Jedes Token zeigt `organizationScoped`, `true` oder `false`.

### Token widerrufen {#revoke-token}

```
DELETE /api/v1/scim/tokens/{tokenId}?clientId=client-id
```

## Tokens {#tokens}

### Benutzer impersonieren {#impersonate-user}

```
POST /api/v1/token?clientId=client-id&userId=user-id&scopes=openid%20profile
```

Stellt im Namen eines Benutzers Tokens aus (Access Token, Refresh Token und, wenn `openid` angefordert wird, ID-Token), ohne dessen Anmeldedaten zu benötigen. Nützlich für Tests und Support. Die Parameter werden als Query-Strings übergeben.

| Query-Parameter | Erforderlich | Beschreibung |
|---|---|---|
| `clientId` | Ja | Der Client, für den die Tokens ausgestellt werden. Die Lebensdauer der Tokens ergibt sich aus der Konfiguration dieses Clients. |
| `userId` | Ja | Der zu impersonierende Benutzer. |
| `scopes` | Nein | **Durch Leerzeichen getrennte** Liste von Scopes (die Leerzeichen URL-kodieren). Ohne Angabe gelten die `AllowedScopes` des Clients. |

Einschränkungen:

- Die Scopes sind auf die `AllowedScopes` des Clients beschränkt; die Anforderung eines Scopes, den der Client selbst nicht anfordern könnte, ergibt `400 invalid_scope`.
- Der Admin-Scope (`AdminApi:Scope`, Standard `authagonal-admin`) kann über diesen Endpunkt **nicht** ausgestellt werden; seine Anforderung ergibt `403 forbidden_scope`. Das verhindert, dass ein (möglicherweise zeitlich begrenztes) Admin-Token ein langlebiges Admin-Access- oder Refresh-Token ausstellt.
- Ein Request, dessen Organisation sich nicht bestimmen lässt, ergibt `400 access_denied` oder `400 account_selection_required`.

Die Antwort ist eine reguläre Token-Antwort mit `access_token`, `refresh_token`, optional `id_token`, `expires_in` und dem gewährten `scope` (durch Leerzeichen getrennt).

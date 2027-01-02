---
layout: default
title: Migration
locale: de
---

# Migration von Duende IdentityServer

Das Paket `Authagonal.Migration` führt eine einmalige Migration von Duende IdentityServer + SQL
Server in die Speicher von Authagonal durch. Dieselbe Engine steht auf zwei Wegen zur Verfügung:

- **Gehosteter Runner** (empfohlen): ein Hintergrunddienst in Ihrem Authagonal-Host, der die
  Migration bei der Bereitstellung einmal ausführt, abhängig von der Cluster-Leader-Rolle und ohne den Start zu blockieren.
- **CLI**: `tools/Authagonal.Migration.Cli`, für lokale bzw. Offline-Läufe gegen ein Table-Storage-Ziel.

SqlClient ist nur in diesem Paket enthalten, sodass Hosts, die nicht migrieren, es nie mitbekommen.

## Vor dem Upgrade: eine unfertige Migration abschließen {#before-you-upgrade-finish-an-unfinished-migration}

**Wenn ein Migrationslauf einer früheren Version oder eines früheren Builds abgebrochen wurde oder fehlschlug, bevor sein MFA-Durchlauf fertig war, schließen Sie die Migration mit der [CLI](#cli) dieser Version ab, bevor der aktualisierte Server Anmeldungen annimmt.**

- **Warum.** Von diesem Lauf geschriebene Benutzer können MFA eingeschaltet und noch keinen Faktor haben. Bis ein MFA-Durchlauf erfolgreich ist, bietet der aktualisierte Server einem solchen Benutzer nach dem Passwort eine neue Einrichtung an. Schließt er sie ab, wird der Authenticator der Quelle nie importiert.
- **Der gehostete Runner kann das nicht leisten.** Er läuft im Hintergrund eines Servers, der bereits lauscht (standardmäßig startet er 30 Sekunden später). Lassen Sie ihn ausgeschaltet, während die CLI läuft.
- **Sind Sie betroffen?** Ja, wenn der Bericht Ihres letzten echten Laufs einen `Mfa:`-Fehler enthält oder der Lauf nie fertig wurde. Zur Prüfung eines Ziels in Azure Table Storage führen Sie die CLI dieser Version mit `--DryRun true` aus: `MfaCredentialsCreated` über `0` bedeutet, dass noch Faktoren zu kopieren sind (die von Benutzern, die noch nicht im Ziel sind, zählen mit). In einer Warnung nennt er außerdem alle, die anstelle des Faktors der Quelle bereits einen eigenen haben.

Führen Sie die CLI aus, bis sie mit `0` endet. Kann die CLI Ihr Ziel nicht schreiben, weil es personenbezogene Daten verschlüsselt oder kein Azure Table Storage ist, halten Sie Anmeldungen vom aktualisierten Server fern, bis der gehostete Runner ohne Fehler durchgelaufen ist. Geben Sie dem Runner eine neue `Migration:Version`: Eine Version vor v0.22.0 konnte einen Lauf als abgeschlossen markieren, obwohl ein Durchlauf fehlgeschlagen war, und der Runner überspringt eine abgeschlossene Version. Unabhängig von Ihrem Ziel hält er diese Markierung in Azure Table Storage und braucht daher `Storage:ConnectionString` oder `Storage:TableServiceUri`. Auf einem SQL- oder DynamoDB-Host, der seinen Provider vor `AddAuthagonal` registriert, wie [Installation](installation) zeigt, verschiebt jede der beiden Einstellungen in der Konfiguration des Servers auch seinen Data-Protection-Schlüsselring in Azure Blob Storage, sodass bereits angemeldete Personen abgemeldet werden; läuft Ihr Server heute nicht mit einer davon, geben Sie sie nur an `AddAuthagonalDuendeMigration`, in einer eigenen `IConfiguration`, die auch den Abschnitt `Migration` enthält, dann bleibt der Schlüsselring, wo er ist.

## Gehosteter Runner {#hosted-runner}

Fügen Sie ihn nach `AddAuthagonal` hinzu (er hängt von den Speichern, dem Secret-Provider und der Cluster-Leader-Rolle ab):

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

Der zweite `Map`-Aufruf ist erforderlich und eigenständig: Dieses Paket referenziert `Authagonal.Server`,
daher kann `MapAuthagonalEndpoints` es nicht erreichen. Ohne ihn antwortet `GET /admin/migration/status` mit 404,
was sich nicht von einer Ablehnung durch die Richtlinie `IdentityAdmin` unterscheiden lässt, und der Lauf protokolliert
beim Start eine entsprechende Warnung.

Konfiguriert wird über den Abschnitt `Migration`:

```json
{
  "Migration": {
    "Enabled": true,
    "DryRun": false,
    "Version": "1",
    "UsersMode": "CreateOnly",
    "MigrateClients": true,
    "MigrateRefreshTokens": false,
    "LeaseWaitMinutes": 10,
    "StartupDelaySeconds": 30,
    "Source": { "ConnectionString": "Server=...;Database=Identity;..." }
  }
}
```

Der Runner:

1. Wartet `StartupDelaySeconds` (die Seed-Dienste werden zuerst fertig; der Start wird nie blockiert).
2. Überspringt den Lauf, wenn für `Version` bereits eine Markierung `Completed` ohne `DryRun` existiert.
3. Wartet bis zu `LeaseWaitMinutes`, um Cluster-Leader zu werden (nur ein Pod führt die Migration aus).
4. Schreibt eine Markierung `Started`, führt die Engine aus und schreibt dann eine Markierung `Completed`/`Failed` mit dem Bericht.

Verliert der Runner während des Laufs die Leader-Rolle, wird die Engine abgebrochen; der neue Leader führt sie erneut aus.
Das ist sicher, weil jeder Durchlauf idempotent ist. Den Fortschritt prüfen Sie unter `GET /admin/migration/status` (geschützt durch die Richtlinie `IdentityAdmin`).

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(Kein Trennzeichen `--` nach dem Image-Namen.) Oder aus dem Quellcode:

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

Die Befehlszeile wird geprüft, bevor eine Verbindung hergestellt oder etwas geschrieben wird. Ein Argument, das das Werkzeug nicht kennt, eine Option ohne ihren Wert oder ein Wert, den es nicht lesen kann (ein Schalter, dem etwas anderes als `true` oder `false` übergeben wird, ein Modus, den es nicht hat), wird gemeldet, und das Werkzeug beendet sich mit `1`. Ein Schalter für sich allein bedeutet `true`, `--dry-run` ist dasselbe wie `--DryRun`, und bei Namen und Werten wird die Groß- und Kleinschreibung ignoriert. `--help` listet die Optionen auf. Ein Testlauf schreibt nichts ins Ziel und legt darin keine Tabellen an.

## Was migriert wird {#what-gets-migrated}

| Quelle (SQL Server) | Ziel | Hinweise |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Benutzer + E-Mail-/Namensindizes | IDs werden unverändert übernommen. Zusammenführung der Claims: `given_name`→FirstName, `family_name`→LastName, `company`→CompanyName, `org_id`→OrganizationId (auch die xmlsoap-Varianten); E-Mail-Claims werden verworfen; alles Übrige → benutzerdefinierte Attribute. Claim-Typen werden ohne Beachtung der Groß- und Kleinschreibung verglichen, daher sind `Company`, `company` und `COMPANY` ein und derselbe Claim, und jeder andere Claim-Typ, `Industry` zum Beispiel, kommt in beliebiger Schreibweise als ein einziges benutzerdefiniertes Attribut an; Claims werden in der Reihenfolge der Claim-`Id` gelesen, und die letzte Zeile eines Typs gewinnt. Fehlende Passwort-Hashes (Benutzer nur mit externem SSO) sind kein Problem. Sofern die Quelltabelle `AspNetUsers` sie enthält, werden auch die Spalten `FirstName`, `LastName`, `DateCreated`, `IsBlocked`, `IsDeleted`, `ChangePassword` und `PhoneNumberConfirmed` übernommen (Schemas im Stil von IdentityExpress; ein reines Duende-Schema ohne diese Spalten wird wie bisher migriert): Eine nicht leere Spalte `FirstName`/`LastName` hat Vorrang vor den Claims `given_name`/`family_name`, ein gesperrter oder gelöschter Benutzer wird inaktiv migriert (`IsActive = false`, er kann sich also nicht anmelden), `DateCreated` wird zum Erstellungsdatum des Benutzers (sonst der Zeitpunkt der Migration), `ChangePassword` bewirkt, dass der Benutzer bei seiner ersten Passwortanmeldung sein Passwort ändern muss, und `PhoneNumberConfirmed` wird neben der Telefonnummer übernommen (siehe unten). BCrypt-, ASP.NET-Identity-V2- und ASP.NET-Identity-V3-Hashes (jede Microsoft-PRF: HMAC-SHA1, SHA256, SHA512) werden unverändert geprüft und bei der nächsten Anmeldung auf natives PBKDF2 umgestellt. |
| `AspNetUserLogins` | UserLogins | Ein Login, den das Ziel bei einem anderen Benutzer hat, bleibt dort, mit einer Warnung; von mehreren Quellzeilen für einen Anbieter und Schlüssel gewinnt eine nicht gelöschte, dann eine nicht gesperrte, dann die niedrigste Benutzer-ID |
| `AspNetRoles` + `AspNetUserRoles` | Rollen + Rollenzuordnungen der Benutzer | Eine Zuordnung von Rollen-ID zu Name löst die Zuweisungen der Benutzer auf |
| `ApiScopes` + `IdentityResources` | Scopes | Bereits vorhandene (per Seed-Konfiguration angelegte) Namen werden übersprungen; Scope-Claims werden kopiert |
| Duende `Clients` + untergeordnete Tabellen | Clients | Secrets werden nach Digest-Länge als `SHA256$`/`SHA512$` gekennzeichnet (andere werden mit einer Warnung verworfen); abgelaufene Secrets werden übersprungen; per Seed-Konfiguration angelegte Clients haben Vorrang (übersprungen) |
| Duende `ApiResources` | (abgeflacht) | Audiences → von der Migration erzeugte Clients; Ressourcen-Claims → von der Migration erzeugte Scopes |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | Die CSV `AllowedDomains` wird in SSO-Domaineinträge aufgeteilt |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | Dieselbe Aufteilung der Domains |
| `AspNetUserTokens` (`AuthenticatorKey`, `RecoveryCodes`) | MfaCredentials | TOTP-Secret base32→geschützt (`duende-totp`); Wiederherstellungscodes gehasht (`duende-rc-{n}`); nur für einen Benutzer mit `TwoFactorEnabled`; vor der Zeile eines Benutzers geschrieben, den der Lauf anlegt; ein Benutzer, der schon im Ziel ist und irgendeine bestätigte Anmeldeinformation hat, wird übersprungen |
| Duende `PersistedGrants` (Refresh Tokens) | Grants | **Mit einem unveränderten Duende nicht möglich**, siehe unten. Erfordert `MigrateRefreshTokens` *und* `SourceGrantKeysAreUnhashed`; andernfalls mit einer Warnung übersprungen, und die Benutzer melden sich neu an. |

### Passwortänderung, Telefonbestätigung, Claims und Spaltentypen {#password-change-phone-confirmation-claims-and-column-types}

Diese optionalen Spalten und Claims von `AspNetUsers` werden gelesen, sofern die Quelle sie hat; eine Quelle ohne sie wird wie bisher migriert.

- **`ChangePassword` wird zur erforderlichen Passwortänderung.** Ein Benutzer, bei dem die Spalte `ChangePassword` gesetzt ist (ein `bit` oder ein Ganzzahltyp, bei dem ein Wert ungleich null als gesetzt gilt; eine fehlende Spalte oder ein NULL gilt als nicht gesetzt), wird mit dem Kennzeichen `PasswordChangeRequired` migriert. Das Kennzeichen verhindert nicht, dass das Passwort funktioniert, sondern verhindert die Sitzung: Bei der ersten Passwortanmeldung des Benutzers, nachdem das Passwort und jeder MFA-Schritt, den der Benutzer hat oder einrichten muss, erfolgreich durchlaufen sind, wird keine Sitzung ausgestellt, und die Anmeldung antwortet mit `403`, `password_change_required` und einem einmal verwendbaren `resetToken`, derselben Art von Token, die eine E-Mail zum Zurücksetzen eines vergessenen Passworts enthält. Die Login-App leitet diese Antwort auf ihre Seite zum Zurücksetzen weiter (`/reset-password?p=<token>&reason=password_change_required`), die erklärt, warum der Benutzer dort ist; mit dem Festlegen des neuen Passworts wird das Kennzeichen gelöscht, und die nächste Anmeldung verläuft ganz normal. Nur Passwortanmeldungen werden gesperrt: SAML-, OIDC- und Passkey-Anmeldungen nicht. Siehe [Auth-API](auth-api#login).
- **`PhoneNumberConfirmed` wird übernommen** (gelesen wie `ChangePassword`), und die Admin-API liefert es neben `phone` zurück: `phoneNumberConfirmed` in den Antworten von Abrufen, Listen, Suchen, Abfragen per E-Mail und Aktualisierungen (siehe [Admin-API](admin-api#users)). Tokens und Userinfo ändern sich nicht: `phone_number_verified` wird nicht ausgegeben.
- **Jeder Claim-Typ unabhängig von der Schreibweise, darunter `Company` und `Industry`.** `Company`, `company` und `COMPANY` setzen alle den Firmennamen des Benutzers, und jeder andere Claim-Typ wird unabhängig von der Schreibweise zu einem einzigen benutzerdefinierten Attribut: `Industry`, `industry` und `INDUSTRY` kommen als eines an (unter der Schreibweise der Claim-Zeile, die zuletzt gelesen wurde).
- **Nicht lesbare Flag-Spalten lassen den Benutzerdurchlauf fehlschlagen.** Eine Spalte `ChangePassword`, `PhoneNumberConfirmed`, `IsBlocked` oder `IsDeleted`, die weder `bit` noch ein Ganzzahltyp ist, lässt den Benutzerdurchlauf fehlschlagen und schreibt keinen Benutzer, statt Benutzer so zu migrieren, als wäre das Flag nicht gesetzt.
- **Spaltentypen der Quelle.** Ein `DateCreated` vom Typ `datetimeoffset`, `datetime` oder `datetime2` wird gelesen (`datetime` und `datetime2` tragen keinen Offset und werden als UTC gelesen), und eine Quelldatenbank, die mit einer Sortierung mit Beachtung der Groß- und Kleinschreibung angelegt wurde (zum Beispiel `Latin1_General_100_CS_AS`), wird ohne Verluste migriert. Die Testsuite migriert je eine davon.

### Eine E-Mail-Adresse, ein Benutzer {#one-email-address-one-user}

Authagonal hält je E-Mail-Adresse einen Benutzer, ohne Beachtung der Groß- und Kleinschreibung verglichen, und eine Duende-Quelle kann mehrere enthalten. Der Benutzerdurchlauf gibt die Adresse einem von ihnen und überspringt die übrigen, mit einer Warnung, die beide IDs nennt:

1. ein Benutzer, der schon im Ziel ist, behält sie, sofern ein `Upsert` ihn nicht auf eine andere Adresse verschiebt;
2. unter `CreateOnly` wird eine Zeile, die schon im Ziel ist, nicht neu geschrieben, sie kann also keine Adresse gewinnen, die sie dort nicht hält;
3. andernfalls schlägt eine nicht gelöschte Zeile der Quelle eine gelöschte, dann eine nicht gesperrte eine gesperrte, dann gewinnt die niedrigste ID in ordinaler Reihenfolge.

Eine Zeile, die das Ziel ablehnt, wird nach den anderen erneut versucht, solange dadurch eine weitere Zeile geschrieben wird. Unter `Upsert` erreicht so eine Adresse, die ein Benutzer aufgegeben hat, den Benutzer, der sie jetzt hat, gleich welcher zuerst geschrieben wird. Zwei Benutzer, die ihre Adressen getauscht haben, blockieren sich gegenseitig; beide werden gemeldet und bleiben, wie sie waren.

Für einen übersprungenen Benutzer ohne Zeile im Ziel wird nichts geschrieben, was an seiner ID hängt (externe Logins, MFA, Refresh Tokens), und jeder Durchlauf zählt das Ausgelassene als übersprungen. Ein übersprungener Benutzer, der schon eine Zeile hat, behält sie unverändert: Nichts anderes, was die Quelle über diese Zeile sagt, auch keine Deaktivierung, wird angewandt, obwohl seine Logins, Faktoren und Refresh Tokens weiterhin kopiert werden. Die Warnung sagt das. Eine übersprungene Zeile ist eine Warnung, kein Fehler: Der Lauf wird abgeschlossen und die CLI endet mit `0`, lesen Sie also die Warnungen des Berichts. Um die Adresse einer anderen Zeile zu geben, korrigieren Sie die Adressen in der Quelle (und löschen Sie den Inhaber im Ziel, falls er schon dort ist) und führen Sie den Lauf erneut aus.

### Benutzer mit Zwei-Faktor-Anmeldung {#two-factor-users}

`TwoFactorEnabled` wird als `MfaEnabled` übernommen, ob ein Faktor kopiert werden kann oder nicht. Nur ein Authenticator-Schlüssel und Wiederherstellungscodes werden migriert, und nur für einen Benutzer mit eingeschalteter Zwei-Faktor-Anmeldung: ASP.NET Identity erzeugt den Schlüssel beim ersten Besuch seiner Einrichtungsseite, bei ausgeschalteter Zwei-Faktor-Anmeldung wurde er also möglicherweise nie bestätigt, und weder er noch die Wiederherstellungscodes werden kopiert. In ASP.NET Identity bedeutet Zwei-Faktor-Anmeldung ohne Authenticator-Schlüssel meist E-Mail- oder SMS-Codes, bei denen es nichts zu kopieren gibt. MFA für diese Benutzer auszuschalten, würde einen Schutz entfernen, den sie hatten, also bleibt es eingeschaltet: Bei ihrer nächsten Anmeldung (per Passwort oder über eine SAML- oder OIDC-Verbindung, die zur MFA auffordert) werden sie aufgefordert, einen Faktor einzurichten, bevor sie eine Sitzung erhalten, unabhängig von der `MfaPolicy` des Clients. Bis dahin entscheidet allein ihr erster Faktor, wer die Einrichtung durchführt.

Ein Benutzer, den der Lauf anlegt, erhält seinen Authenticator-Schlüssel und seine Wiederherstellungscodes vor seiner Zeile, sodass der Lauf in ein Ziel schreiben kann, das bereits Anmeldungen bedient. Dieselbe Reihenfolge gilt, wenn `Upsert` MFA für einen Benutzer einschaltet, der schon dort ist. Lässt sich ein Faktor nicht speichern, wird die Zeile nicht geschrieben, der Benutzerdurchlauf schlägt fehl, und ein erneuter Lauf schließt ihn ab. Bis der MFA-Durchlauf am Ende sie erreicht, kann ein Benutzer, der die Zwei-Faktor-Anmeldung in der Quelle einschaltet, während der Lauf Benutzer liest, weiterhin MFA eingeschaltet und keinen Faktor haben, ebenso wie einer, [den ein früherer Lauf so hinterlassen hat](#before-you-upgrade-finish-an-unfinished-migration).

Ein erneuter Lauf mit `Upsert` schaltet MFA nicht aus für einen Benutzer, der im Ziel MFA eingeschaltet und einen bestätigten Faktor hat, was auch immer die Quelle sagt. Wird die Zwei-Faktor-Anmeldung in der Quelle ausgeschaltet, nachdem ein solcher Benutzer migriert wurde, erreicht ihn das also nicht; setzen Sie ihn im Ziel zurück, wenn Sie das möchten.

**Bekannte Einschränkung: Konten, die eine frühere Version oder ein früherer Build migriert hat.** Deren Lauf kopierte Schlüssel und Wiederherstellungscodes von Benutzern mit ausgeschalteter Zwei-Faktor-Anmeldung, und deren `Upsert`-Wiederholung konnte MFA trotz eines im Ziel eingerichteten Faktors ausschalten. Ein Lauf mit dieser Version ändert beides nicht. Infrage kommen die Benutzer der Quelle mit `TwoFactorEnabled` false; `GET /api/v1/profile/{userId}/mfa` zeigt, welcher Aufmerksamkeit braucht:

- `enabled` ist `false`, während `methods` einen Faktor aufführt, dessen Name nicht auf `(pending)` endet: MFA ist aus, obwohl ein Faktor hinterlegt ist, und ein Passwort allein kann eine Anmeldemethode hinzufügen.
- `methods` führt die Id `duende-totp` oder `duende-rc-{n}` auf: Der Schlüssel der Quelle oder ein Wiederherstellungscode liegt am Konto und wird als zweiter Faktor akzeptiert, sobald MFA eingeschaltet ist.

`DELETE /api/v1/profile/{userId}/mfa` entfernt alle Faktoren, schaltet MFA aus und beendet die Sitzungen des Benutzers; unter einer `Required`-Richtlinie richtet er bei der nächsten Anmeldung erneut ein. `DELETE /api/v1/profile/{userId}/mfa/{credentialId}` entfernt einen.

Der Lauf warnt mit der Anzahl der Benutzer, die er mit eingeschalteter MFA und ohne Faktor übernimmt (eine nie abgeschlossene Faktoreinrichtung zählt nicht als Faktor), und mit den IDs der ersten 20 (nach ID-Reihenfolge), damit Sie sie vorab informieren oder zurücksetzen können.

## Optionen {#options}

| Option | Standard | Beschreibung |
|---|---|---|
| `Enabled` | `false` | Hauptschalter für den gehosteten Runner |
| `DryRun` | `false` | Durchläuft die Quelle und erstellt den vollständigen Prüfbericht (Zeichensatz und Länge der IDs, doppelte E-Mail-Adressen, Bestand an Tabellen und Spalten, Zählungen pro Durchlauf), ohne zu schreiben. Seine Benutzer- und Login-Zahlen und Kollisionswarnungen sind die eines echten Laufs gegen das Ziel, wie es ist, mit einer Ausnahme: Ein Testlauf repariert keinen Index; wo also ein nicht nach E-Mail indizierter Benutzer im Ziel eine Adresse mit einem anderen teilt, kann er den anderen als Gewinner nennen |
| `Version` | `"1"` | Markierung des Laufs. Erhöhen Sie sie, um einen Delta-Durchlauf erneut auszuführen. Nur eine Markierung `Completed` ohne `DryRun` verhindert einen erneuten Lauf |
| `UsersMode` | `CreateOnly` | `CreateOnly` überspringt vorhandene Benutzer; `Upsert` überschreibt sie. **Nach der Umstellung nie `Upsert` verwenden**: Es schreibt die Quelle über das, was sich hier seither geändert hat (Passwörter, Sperren, Deaktivierungen, den Security Stamp, Profilfelder). MFA bleibt für einen Benutzer mit einem bestätigten Faktor hier eingeschaltet. [Was überschrieben wird](#what-an-upsert-rerun-overwrites). |
| `MigrateClients` | `true` | OAuth-Clients migrieren. Per Seed-Konfiguration angelegte Clients haben immer Vorrang, vorhandene Clients werden übersprungen |
| `MigrateRefreshTokens` | `false` | Aktive Refresh Tokens einbeziehen. Erfordert `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | Sichert zu, dass `PersistedGrants.Key` in der Quelle die Handles unverändert enthält. Trifft nur auf einen Fork mit eigenem Grant-Speicher zu |
| `Source:ConnectionString` | *(keiner)* | Verbindung zum SQL Server mit der Duende-Quelle |
| `MaxDegreeOfParallelism` | `32` | Begrenzte Schreibparallelität für die Durchläufe mit hohem Volumen (Benutzer, externe Logins, MFA, Refresh Tokens). Senken Sie den Wert für kleine oder zur Drosselung neigende Konten; `1` ist vollständig sequenziell |
| `LeaseWaitMinutes` | `10` | Gehosteter Runner: Nach dieser Zeit wird das Warten auf die Cluster-Leader-Rolle aufgegeben; ein späterer Neustart versucht es erneut |
| `StartupDelaySeconds` | `30` | Gehosteter Runner: Verzögerung vor dem Start, damit die Seed-Dienste fertig werden und der Start nicht blockiert wird |

## Idempotenz und Delta-Durchläufe {#idempotency--delta-sweeps}

Jeder Durchlauf ist idempotent (Überspringen, wenn vorhanden, deterministische MFA-IDs), daher kann die Migration gefahrlos erneut ausgeführt werden. Ein Lauf, der zwischen dem Schreiben der Zeile eines Benutzers und seines E-Mail-Index gestoppt wurde, lässt diesen Benutzer bis zum nächsten Lauf, der ihn indiziert, per E-Mail unauffindbar.
Führen Sie sie einige Tage vor der Umstellung aus und erhöhen Sie dann kurz vor der Umstellung `Version` für einen abschließenden Delta-Durchlauf, der die
seitdem registrierten Benutzer übernimmt. Vorhandene Datensätze werden übersprungen (oder unter `Upsert` aktualisiert), nie dupliziert.

Führen Sie immer nur eine Migration aus: weder die CLI neben dem gehosteten Runner noch zwei CLI-Läufe. Ein Lauf, der feststellt, dass ein anderer gerade die Zeile eines Benutzers geschrieben hat, nimmt die Faktoren zurück, die er für diesen Benutzer geschrieben hat, und das sind auch die des anderen Laufs. Sein MFA-Durchlauf kopiert sie erneut, schlägt aber sein Benutzerdurchlauf fehl, bleibt der Benutzer mit eingeschalteter MFA und ohne Faktor zurück.

### Was ein erneuter Lauf mit `Upsert` überschreibt {#what-an-upsert-rerun-overwrites}

Bei einem Benutzer, der schon im Ziel ist, ersetzt ein erneuter Lauf mit `Upsert` den Benutzerdatensatz durch einen aus der Quelle gebildeten. Nichts wird zusammengeführt, daher geht alles verloren, was hier seither geändert wurde:

- **Passwort**: der Hash der Quelle. Ein hier gesetztes oder zurückgesetztes Passwort ist weg, und ein Benutzer ohne Passwort in der Quelle hat danach keines. Eine Passwort- oder Claim-Änderung, die noch auf die Bestätigung der Adresse wartet, wird verworfen.
- **Security Stamp**: der der Quelle, oder ein neuer, wo die Quelle keinen hat.
- **Sperre und Fehlversuche**: Ende der Sperre, ob Sperren gilt und die Zahl der fehlgeschlagenen Anmeldungen kommen aus der Quelle; eine hier gesetzte Sperre wird also aufgehoben.
- **Eine Deaktivierung wird rückgängig gemacht**: Der Benutzer ist aktiv, sofern die Quelle für ihn nicht `IsBlocked` oder `IsDeleted` gesetzt hat.
- **Eine SCIM-Löschung wird rückgängig gemacht**: Die Löschmarkierung wird entfernt, ebenso die externe ID und der Vermerk, welcher SCIM-Client den Benutzer angelegt hat; dieser Client sieht ihn an den mandantenweiten SCIM-Endpunkten also nicht mehr.
- **E-Mail und ihre Bestätigung**: Adresse und `EmailConfirmed` der Quelle. Ein Konto, das darauf wartet, dass eine [geänderte Adresse](scim#a-change-of-address) aus einem Verzeichnis nachgewiesen wird, wartet weiter, außer die Quelle hat die Adresse, für die es zuletzt nachgewiesen war.
- **Profilfelder**: Vorname, Nachname, Firma, Organisations-ID und benutzerdefinierte Attribute sind die aus den Spalten und Claims der Quelle; ein hier ergänztes Attribut wird also entfernt. Telefonnummer, deren Bestätigung und die erforderliche Passwortänderung kommen ebenfalls aus der Quelle. Sprache (Locale) und Zeitpunkt der letzten Anmeldung werden gelöscht, und das Erstellungsdatum ist `DateCreated` der Quelle oder der Zeitpunkt des Laufs.
- **Rollen**: die aus `AspNetUserRoles` der Quelle. Eine hier erteilte Rolle wird entfernt, eine hier entzogene kehrt zurück.
- **Ein MFA-Zurücksetzen wird rückgängig gemacht**: Bei einem Benutzer, für den in der Quelle die Zwei-Faktor-Authentifizierung eingeschaltet ist und der seit dem Zurücksetzen hier keinen Faktor eingerichtet hat, werden der Authenticator-Schlüssel und die Wiederherstellungscodes der Quelle erneut geschrieben, und MFA wird eingeschaltet. Ein hier bereits verwendeter Wiederherstellungscode gilt wieder.

MFA bleibt für einen Benutzer mit einem bestätigten Faktor hier eingeschaltet, hier hinzugefügte externe Logins bleiben, und der Lauf schreibt keine Organisationsmitgliedschaften.

Auch ein erneuter Lauf mit `CreateOnly` nach einem solchen Zurücksetzen schreibt diese Faktoren zurück, lässt MFA aber ausgeschaltet; das Einrichten einer Authenticator-App wird dann mit `409` beantwortet. Setzen Sie den Benutzer erneut zurück, um sie zu entfernen.

Ein hier gelöschter Benutzer ist nicht mehr im Ziel, daher legt ein erneuter Lauf, in beiden Modi, ihn wieder an.

**Führen Sie die Migration nach der Umstellung nicht erneut aus.** Wenn es sein muss, schalten Sie zuvor in der Quelle die Benutzer ab, die hier deaktiviert oder gelöscht sind: Setzen Sie `IsBlocked` oder `IsDeleted`, wo die Quelle diese Spalten hat, oder nehmen Sie sie aus der Quelle heraus; dann bleibt ihr Datensatz hier, wie er ist.

## Was NICHT migriert wird {#what-is-not-migrated}

- **Aktive Refresh Tokens bei einem unveränderten Duende.** Der `DefaultGrantStore` von Duende speichert nie ein
  Handle eines Refresh Tokens: `PersistedGrants.Key` enthält `base64(SHA-256(handle + ":" + grantType))`, und
  das vorgelegte Handle wird beim Nachschlagen erneut gehasht. Das Handle lässt sich daher aus der
  Quelldatenbank nicht wiederherstellen, und migrierte Zeilen wären dauerhaft nicht einlösbar. Das ist schlimmer, als nicht zu
  migrieren, weil der Bericht sie als erzeugt zählt und der Fehler erst bei der ersten
  Token-Erneuerung nach der Umstellung sichtbar wird. Planen Sie die Umstellung mit einer erneuten Anmeldung ein oder betreiben Sie während
  des Übergangszeitraums eine Zwischenschicht, die aus beiden Systemen liest. `SourceGrantKeysAreUnhashed` existiert nur für einen Fork, dessen Grant-Speicher
  Handles unverändert speichert, und ein solcher Fork ist auch dafür verantwortlich, `PersistedGrants.Data` aus
  der `RefreshToken`-Struktur von Duende in `RefreshTokenData` zu übersetzen.
- **SCIM-Tokens und -Gruppen**, **Benutzer-Provisionierungen**: kein Gegenstück in Duende; sie beginnen leer. Führt Ihre App die migrierten Personen bereits, muss sie auf `/try` für sie mit `alreadyExists: true` antworten, sonst löscht eine fehlgeschlagene erste Provisionierung ihr App-Konto (siehe [Apps, die der Benutzer bereits hatte](provisioning#apps-the-user-already-had)).
- **Signaturschlüssel**: nicht automatisiert. Damit bestehende Tokens über die Umstellung hinweg gültig bleiben, exportieren Sie den RSA-
  Signaturschlüssel aus Duende und importieren ihn kurz vor der Umstellung in die Tabelle `SigningKeys`.

## Strategie für die Umstellung {#cutover-strategy}

Aktualisieren Sie ein Deployment, bei dem ein früherer Migrationslauf nicht fertig wurde? Lesen Sie zuerst [Vor dem Upgrade](#before-you-upgrade-finish-an-unfinished-migration).

1. Unsichtbar bereitstellen (`Enabled=false`).
2. `Enabled=true, DryRun=true` → Neustart → den Bericht unter `/admin/migration/status` prüfen.
3. `DryRun=false` → Neustart → prüfen, dass die Markierung `Completed` ist, und Anmeldungen stichprobenartig testen.
4. `Version` für den abschließenden Delta-Durchlauf erhöhen, dann Clients und BFFs auf Authagonal umstellen. **Rechnen Sie mit einer
   erzwungenen erneuten Anmeldung**, siehe oben.
5. Überwachen; Rollback = zurück auf die unveränderte Duende-Bereitstellung umstellen.

## NDJSON-Benutzerimport {#ndjson-user-import}

Eine zweite, unabhängige Importquelle im selben Paket `Authagonal.Migration`: eine flache NDJSON-Datei
(ein JSON-Objekt pro Zeile) statt einer Live-Datenbankverbindung, und nur Benutzer, keine Clients, Rollen,
Scopes oder Föderationskonfiguration. Gedacht für die Migration der eigenen Benutzertabelle einer Altanwendung (ein selbst gebauter
ASP.NET-Identity-Speicher, eine nach bcrypt exportierte Rails/Devise-Tabelle, eine Node-App mit scrypt, ...), damit Benutzer
sich weiter mit ihrem alten Passwort anmelden können, während es bei ihrer nächsten erfolgreichen Anmeldung transparent auf natives PBKDF2 neu gehasht wird.
Das ist derselbe Weg des verzögerten Neu-Hashens, auf den sich der Duende-Import oben stützt.

### Datensatzschema {#record-schema}

Ein JSON-Objekt pro Zeile. `email` ist das einzige Pflichtfeld; alle anderen Felder sind optional. **Unbekannte
Felder auf oberster Ebene lassen die Zeile fehlschlagen** (standardmäßig strikt), sofern nicht `--AllowUnknownFields true` übergeben wird.

| Feld | Typ | Hinweise |
|---|---|---|
| `email` | string | Pflicht. Muss eine plausible E-Mail-Adresse sein. Schlüssel für Duplikate ohne Beachtung der Groß- und Kleinschreibung. |
| `username` | string | Keine eigene Spalte in `AuthUser`, wird in `CustomAttributes["username"]` gespeichert. |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | Keine eigene Spalte, wird in `CustomAttributes["displayName"]` gespeichert. |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`. Fehlt es, gilt `false`. |
| `passwordHash` | string | → `AuthUser.PasswordHash`, wird **unverändert** gespeichert. Jedes Format, das `PasswordHasher` bei der Anmeldung erkennt (bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`, ASP.NET Identity V3, scrypt `$s2$`), wird unverändert geprüft und von dort auf natives PBKDF2 umgestellt. Über "nicht leer" hinaus wird nichts geprüft; ein fehlerhafter Hash lässt sich bei der Anmeldung einfach nicht verifizieren, genau wie außerhalb einer Migration. Lassen Sie es bei Benutzern nur mit SSO oder ohne Passwort weg. |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | Wird in `AuthUser.CustomAttributes` zusammengeführt |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`. Fehlt es, ist der Benutzer aktiv. Wird ein bestehendes Konto deaktiviert, enden auch die an es verschickten Links, siehe unten. |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`. Fehlt es, gilt der Importzeitpunkt. |
| `externalId` | string | → `AuthUser.ExternalId`, dasselbe Feld, das der Duende-Import mit der Benutzer-ID der Quelldatenbank belegt. |

Wenn `--OnDuplicate update` ein aktives Konto deaktiviert (`"disabled": true`), funktionieren die an es verschickten Links zum Zurücksetzen des Passworts,
zur Einladung und zur E-Mail-Bestätigung nicht mehr und bleiben tot, wenn das Konto wieder
aktiviert wird: Der Import gibt dem Konto einen neuen Security Stamp und entfernt seine Grants zum Zurücksetzen und
zur Einladung. Denselben Datensatz erneut zu importieren, ändert keines von beiden. Beendet werden nur die Links; anders als
die Deaktivierung durch einen Administrator widerruft der Import die anderen Grants des Kontos, etwa Refresh
Tokens, nicht.

Beispieldatei (5 Zeilen):

```ndjson
{"email":"ada.lovelace@legacy.example.com","givenName":"Ada","familyName":"Lovelace","passwordHash":"$2b$12$KIXQ8N6Qe0m6b6b6b6b6bOQe0m6b6b6b6b6b6b6b6b6b6b6b6b6b6","roles":["admin"],"organizationId":"org-legacy-1","externalId":"42"}
{"email":"bob@legacy.example.com","emailVerified":true,"attributes":{"dept":"eng"},"createdAt":"2019-03-04T00:00:00Z"}
{"email":"carol@legacy.example.com","disabled":true,"phoneNumber":"+61400000000"}
{"email":"dave@legacy.example.com","username":"dave1998","displayName":"Dave K."}
{"email":"erin@legacy.example.com"}
```

### CLI {#cli-1}

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- import-ndjson-users \
    --Input ./users.ndjson \
    --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
    --DryRun true \
    --OnDuplicate skip \
    --BatchSize 500 \
    --AllowUnknownFields false \
    --ContinueOnError false \
    --AllowPlaintextPii true
```

Gleiches Ziel (Azure Table Storage) und gleiche Sperre für PII im Klartext wie bei der Duende-CLI oben: Diese Quelle schreibt
`AuthUser`-Zeilen direkt in Table Storage, ohne einen im Host registrierten `IFieldCipher`/`IIndexTokenizer`. Daher
verweigert sie die Ausführung, solange `--AllowPlaintextPii true` nicht bestätigt, dass im Ziel keines von beiden konfiguriert ist (alternativ
binden Sie `NdjsonUserImportEngine` in den DI-Container des Hosts selbst ein, wo diese Erweiterungspunkte aufgelöst werden).
Anders als bei der Duende-CLI gibt es keine Sperre `--AllowPlaintextSecrets`: Diese Quelle schreibt nie TOTP-Secrets für MFA
oder OAuth-Client-Secrets, sondern nur Profilfelder der Benutzer und einen unverändert gespeicherten Passwort-Hash.

### Optionen {#options-1}

| Option | Standard | Beschreibung |
|---|---|---|
| `--Input` | *(Pflicht)* | Pfad zur NDJSON-Datei |
| `--Target:ConnectionString` | *(Pflicht)* | Verbindungszeichenfolge für Azure Table Storage |
| `--DryRun` | `false` | Jede Zeile parsen und prüfen, Duplikate gegen das Ziel auflösen und den vollständigen Bericht erstellen, ohne etwas zu schreiben |
| `--OnDuplicate` | `skip` | Umgang mit einer Zeile, deren E-Mail-Adresse (ohne Beachtung der Groß- und Kleinschreibung) bereits einem vorhandenen Benutzer entspricht: `skip` (unverändert lassen, idempotent), `update` (die vorhandenen Felder der Zeile in den bestehenden Benutzer übernehmen) oder `fail` (den Lauf sofort abbrechen) |
| `--BatchSize` | `500` | Anzahl der Zeilen zwischen zwei Fortschrittsmeldungen im Log. Kein Mechanismus zum gebündelten Schreiben: `IUserStore` hat keine Massen-API, daher ist jeder Import bzw. jede Aktualisierung weiterhin ein einzelner Aufruf des Speichers |
| `--AllowUnknownFields` | `false` | JSON-Eigenschaften auf oberster Ebene außerhalb des obigen Schemas akzeptieren und ignorieren, statt die Zeile fehlschlagen zu lassen |
| `--ContinueOnError` | `false` | Mit 0 beenden, auch wenn eine oder mehrere Zeilen beim Parsen oder Prüfen fehlgeschlagen sind. Gilt nicht für `--OnDuplicate fail`, das den Lauf unabhängig von diesem Flag immer abbricht |

### Ausgabe der Zusammenfassung und Exit-Codes {#summary-output--exit-codes}

Der Bericht wird als JSON ausgegeben: `TotalLines`, `Imported`, `Updated`, `Skipped`, `Failed` und die ersten
20 `Failures` (`LineNumber` + `Reason`). Leere Zeilen werden nirgends gezählt. Exit-Codes:

- `0`: Erfolg (oder `--ContinueOnError true` mit einer oder mehreren fehlgeschlagenen Zeilen)
- `1`: Eine oder mehrere Zeilen sind beim Parsen oder Prüfen fehlgeschlagen, und `--ContinueOnError` war nicht gesetzt
- `2`: Der Lauf wurde abgebrochen: `--OnDuplicate fail` ist auf eine vorhandene E-Mail-Adresse gestoßen

Eine fehlende Pflichtoption oder ein Argument, das das Werkzeug nicht versteht, beendet es ebenfalls mit `1`, bevor eine Verbindung hergestellt wird.

### Idempotenz {#idempotency}

Mit dem Standard `--OnDuplicate skip` bewirkt ein erneuter Lauf mit unveränderter Datei beim zweiten Mal nichts:
Jede Zeile, deren E-Mail-Adresse bereits existiert, wird als übersprungen gezählt, und nichts wird geschrieben. Auch `update` kann gefahrlos
erneut ausgeführt werden (es wendet immer dieselben Felder erneut an); `fail` ist für einen einmaligen Import gedacht, der nie
stillschweigend mit vorhandenen Konten kollidieren darf.

### Was NICHT importiert wird {#what-is-not-imported}

- **Rollen, Scopes, OAuth-Clients, Föderationskonfiguration.** Diese Quelle umfasst nur Benutzer: Wenn Sie auch diese Daten benötigen,
  sehen Sie sich den Duende-Import oben an.
- **MFA-Berechtigungsnachweise, externe Logins.** Nicht Teil des Schemas; fügen Sie sie nach dem Import über die üblichen Abläufe zur
  MFA-Einrichtung bzw. für SSO hinzu.

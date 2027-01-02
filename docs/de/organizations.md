---
layout: default
title: Organisationen
nav_order: 14
locale: de
---

# Organisationen

Eine Organisation ist ein Kunde innerhalb Ihres Mandanten. Ein Deployment kann viele davon bedienen: Jede hat ihre eigene Identität, ihre eigenen Mitglieder und ihre eigene `org_id` in den Tokens, die Ihre Anwendungen erhalten.

## Überblick {#overview}

Vor den Organisationen trug ein Benutzerdatensatz einen `OrganizationId`-String (geschrieben von der TCC-Provisionierung oder durch die Bindung eines SCIM-Tokens), und dieser String wurde als Claim `org_id` ausgegeben. Es gab keinen Ort, an dem festgehalten wurde, was die Organisation *war*, wer zu ihr gehörte oder ob man sich überhaupt als sie authentifizieren konnte.

Eine `Organization` gibt ihr einen Datensatz: eine unveränderliche, opake ID, einen unveränderlichen, im Mandanten eindeutigen Slug, einen Anzeigenamen, ein Aktivierungsflag, eine Sammlung von Metadaten und eine Branding-Überschreibung. Eine `OrganizationMembership` hält fest, wer dazugehört, und ist das, was die Ausstellung eines Tokens für diese Organisation tatsächlich autorisiert.

**Wofür das gedacht ist.** Ein ISV, dessen Produkt pro Kunde bereitgestellt wird (eine App-Instanz, eine Datenbank, aufgelöst über den Hostnamen), registriert einen Mandanten und eine Organisation pro Kunde. Seine Anwendung liest `org_id` aus dem Access Token und weist alles zurück, was nicht die Instanz ist, die sie bedient. Die Routing-Entscheidung, die die Anwendung früher selbst getroffen hat, trifft jetzt der Autorisierungsserver, und sie wird durch einen signierten Claim belegt.

**Der Mandant bleibt die Isolationsgrenze.** Ein Signaturschlüssel, ein Issuer, ein Benutzerspeicher. Eine Organisation unterteilt Identitäten *innerhalb* dieser Grenze; sie schafft keine zweite. Zwei Organisationen in einem Mandanten teilen sich ein Benutzerverzeichnis, und ein Benutzer kann mehreren angehören.

**Noch nicht unterstützt:**

- **Keine Organisationsauswahl.** Ein Benutzer, der mehreren Organisationen angehört, erhält bei einer Anfrage, die keine nennt, `account_selection_required`, einen Fehler, auf den die Relying Party reagieren kann, indem sie es mit einem Parameter erneut versucht. Es gibt keine gehostete Seite, die ihn zur Auswahl auffordert.
- **Keine delegierte Verwaltung von Organisationen.** Es gibt keine Berechtigung, mit der der eigene Administrator eines Kunden dessen Mitglieder verwalten könnte.

## Eine Organisation anlegen {#creating-an-organization}

Organisationen werden über `IOrganizationStore` gespeichert. Bevor eine angelegt werden kann, ist eine dauerhafte Implementierung erforderlich. Der eingebaute Standard ist leer und schreibgeschützt und lehnt Schreibvorgänge mit einer Meldung ab, die die fehlende Registrierung benennt. Das ist Absicht: Organisationsdatensätze entscheiden über die Ausstellung von Tokens, und ein prozesslokales Dictionary würde auf jedem Knoten, der einen Widerruf nicht mitbekommen hat, weiter Tokens ausstellen.

Ein eigener Organisationsspeicher muss `Organization.SignInRules`, `Organization.Scim` und `Organization.DomainsCheckedAt` und zu jeder Domain `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt` persistieren. Ein eigener Mitgliedschaftsspeicher muss `GroupRoles`, `NeverAdmitted` einer Mitgliedschaft und ihre gesamte `Scim`-Verknüpfung persistieren, darunter `TurnedOff` und `RefusedUserName`. Ein eigener Speicher für SCIM-Tokens muss `ScimToken.OrganizationScoped` persistieren: Ein organisationsbezogenes Token, das ohne diesen Wert zurückgelesen wird, wird mit `401` abgelehnt. Ein eigener Speicher für SCIM-Gruppen muss bei jedem Schreibvorgang eine neue `ScimGroup.WriteId` setzen und sie sowie `ScimGroup.Unconfirmed` persistieren.

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` muss `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$` entsprechen: 1 bis 64 Zeichen aus Kleinbuchstaben, Ziffern und innenliegenden Bindestrichen, ohne Bindestrich am Anfang oder Ende. Kleinbuchstaben deshalb, weil der Parameter `organization` vor der Slug-Suche in Kleinbuchstaben umgewandelt wird; ein Slug mit Großbuchstaben wäre also ein Wert, den keine Anfrage je auflösen könnte.

`Slug` muss innerhalb des Mandanten eindeutig sein, und **IDs und Slugs teilen sich einen Namensraum**: Ein Store lehnt einen Upsert ab, dessen Slug bereits von einer anderen Organisation belegt ist, ebenso einen, dessen Slug der ID einer anderen Organisation entspricht oder dessen ID dem Slug einer anderen entspricht. Zwei Datensätze, die auf denselben Wert antworten, würden dazu führen, dass der Parameter `organization` die eine Organisation meint, während jede gespeicherte ID die andere meint.

`Id` muss `^[A-Za-z0-9._~-]{1,200}$` entsprechen: dieselbe Form wie der Parameter `organization`, sodass sich jede ID immer als solcher senden lässt. Eine ID außerhalb dieser Form ist eine ID, die keine Anfrage auswählen kann, und ein darauf beschränkter Client würde jede Anfrage ablehnen.

`Id` **sollte** außerdem mindestens ein Zeichen enthalten, das in einem Slug nicht vorkommen darf: einen Großbuchstaben, `.`, `_` oder `~`. IDs und Slugs teilen sich einen Namensraum für die Suche, und ein Wert nur aus Kleinbuchstaben wird zuerst als Slug aufgelöst. Eine ID, die selbst die Form eines Slugs hat, könnte deshalb später beim Anlegen abgelehnt werden, weil jemand diesen Slug belegt hat, während eine ID mit einem Nicht-Slug-Zeichen das nie kann. Die empfohlene Form für neue IDs ist ein opaker Wert mit dem Präfix `org_` (`org_7f3a9c`): `_` ist in Slugs nicht zulässig, also garantiert das allein schon das Präfix. Eine Konvention wird nicht erzwungen, und die bereits im Feld stehenden Werte sind beliebig: Sie stammen aus der TCC-`/try`-Antwort einer nachgelagerten App (`TccProvisioningOrchestrator`) oder aus der SCIM-Token-Bindung eines Betreibers (`ScimToken.OrganizationId`, von `ScimUserEndpoints` auf neue Benutzer gestempelt).

`Id` und `Slug` sind in der Praxis beide unveränderlich. Relying Parties vergleichen sie mit der Instanz, die sie bedienen, und werden sie fest einprogrammieren; eine Änderung an einem der beiden ist daher ein Ausfall ohne Fehlermeldung. `DisplayName` ist frei änderbar und ist das, was eine Oberfläche anzeigt.

## Mitgliedschaft gewähren {#granting-membership}

```csharp
await membershipStore.UpsertAsync(new OrganizationMembership
{
    OrganizationId = "org_7f3a",
    UserId = user.Id,
    Status = MembershipStatus.Active,
    JoinedAt = DateTimeOffset.UtcNow,
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Status` ist `invited`, `active` oder `suspended`. **Nur `active` autorisiert die Ausstellung von Tokens.** Die eigene `OrganizationId` des Kontos stammt nicht aus einer Mitgliedschaft, und eine `invited`-Mitgliedschaft nimmt ihr nichts: Wer eingeladen ist und dessen Konto die Organisation bereits nennt, erhält weiterhin `org_id` (Regel 5 weiter unten). Wer sperrt statt zu löschen, behält die Aufzeichnung darüber, wer wen eingeladen hat. Einen vierten Wert, `removed`, schreibt nur ein [SCIM-`DELETE`](scim#accounts-and-active) aus dem Verzeichnis einer Organisation, und zwar dort, wo das Löschen der Zeile die Person nicht draußen halten würde. Er ist keine Mitgliedschaft: Die Mitglieder-API und SCIM zeigen ihn nicht an, und wird die Person über eine der beiden hinzugefügt, ersetzt eine neue Zeile die alte. Ein Host, der `IOrganizationMembershipStore` selbst liest, sieht diese Zeilen und muss sie überspringen. Ein `DELETE` eines Administrators auf eine `removed`-Zeile über die Mitglieder-API antwortet `204` und hebt die Sperre des Verzeichnisses auf: Ist die automatische Mitgliedschaft eingeschaltet, ist eine berechtigte Person beim nächsten Token wieder Mitglied. Keine Route listet diese Zeilen auf.

### Einladungen {#invitations}

Eine `invited`-Zeile trägt `InvitedByUserId`, `InvitedAt` und alle Rollen, die der eingeladenen Person angeboten wurden. Die Admin-API schreibt eine solche Zeile, wenn sie jemanden in eine Organisation einlädt ([Personen einladen](#inviting-people)); ein Host kann sie auch selbst schreiben. Die Bibliothek stuft die Zeile an drei Stellen auf `active` hoch (behält dabei Rollen, einladende Person und Einladungszeitpunkt bei und setzt `JoinedAt`):

- **Annahme der Einladung.** Wer über den Einladungslink ein Passwort festlegt, bestätigt damit die Adresse; der Aktivierungs-Hook der Bibliothek setzt dann jede `invited`-Mitgliedschaft dieses Benutzers auf `active` und schreibt `organization.member.joined`.
- **Anmeldung über eine organisationsbezogene SAML- oder OIDC-Verbindung.** Wenn der eigene IdP der Organisation für die Person bürgt, gilt die Einladung als angenommen (`FederatedOrganizationBinding`, 0.30.2). Ohne das würde eine eingeladene Person, die sich immer nur per SSO anmeldet, von der Mitgliedschaftsprüfung kein Token erhalten.
- **Automatische Mitgliedschaft** (unten), wenn der Benutzer die Voraussetzungen erfüllt. Sie setzt `JoinedAt` nur bei einer Anmeldung der Person selbst.

Ein [Verzeichnis](scim#changing-people) verschiebt die Adresse einer Person nur, wenn sie keine **offene Einladung** hat, gleich von welcher Organisation. Eine Einladung ist vom Einladen an offen, bis die Person sie annimmt, und beendet wird sie dadurch:

- die Person folgt einem zugesendeten Link (E-Mail-Bestätigung, Passwort-Zurücksetzung oder Einladung): jede offene Einladung des Kontos;
- eine Anmeldung über die eigene SAML- oder OIDC-Verbindung der Organisation: die Einladung dieser Organisation;
- eine eigene Anmeldung, bei der die [automatische Mitgliedschaft](#verified-domains-and-automatic-membership) die Person aufnimmt oder sie bereits als aktives Mitglied vorfindet: die Einladung dieser Organisation;
- ein Administrator fügt das Mitglied als `active` hinzu oder setzt es auf `active`: die Einladung dieser Organisation.

Nichts, was ein Verzeichnis tut, beendet eine Einladung (Anlegen, `active: true`, `PUT`, `PATCH`), und auch nicht das Entfernen des Mitglieds (durch ein Verzeichnis oder einen Administrator) oder das erneute Hinzufügen. Solange sie offen ist, ist die Mitgliedschaft `invited` oder hat `InvitedAt` und kein `JoinedAt`. Setzt ein Administrator ein Mitglied, das angenommen hatte, zurück auf `invited`, entsteht eine neue offene Einladung. `JoinedAt` wird dafür geleert. Eine geänderte Mitgliedschaft vermerkt nichts über die Adresse; ob ein erneutes Senden der Einladung Passwort, Faktoren und externe Anmeldungen behält, hängt also davon ab, ob für die Adresse eine Annahme vermerkt ist (siehe unten). Entfällt eine Mitgliedschaft mit offener Einladung, hält das Konto das im Attribut `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}` fest. Auch das Löschen der Organisation lässt ihre Einladung auf diese Weise offen, mit einer Ausnahme für eine Mitgliedschaftszeile, die beim Löschen der Organisation noch vorhanden ist: Ist auf dem Konto für seine jetzige Adresse eine Annahme vermerkt oder hat das Verzeichnis einer Organisation das Konto angelegt und ist noch damit verknüpft, wird kein Vermerk geschrieben, ein früherer dieser Organisation wird entfernt, und diese Einladung ist nicht mehr offen. Ist keine Zeile mehr vorhanden, bleibt ein Vermerk aus einer früheren Entfernung bestehen. Manche Konten sind bereits in Gebrauch: eines, für dessen jetzige Adresse eine Annahme vermerkt ist, eines, das sich schon angemeldet hat (eine vermerkte Anmeldung oder ein verknüpftes externes Login), oder eines, das das Verzeichnis einer Organisation angelegt hat und noch damit verknüpft ist. Bei einem solchen Konto gilt ein Vermerk über eine Organisation, die inzwischen gelöscht wurde, nicht mehr als offene Einladung, er hindert ein Verzeichnis also nicht daran, die Adresse zu ändern. Bei jedem anderen Konto gilt er weiterhin. Ist dort kein Platz mehr für diesen Vermerk und bleibt keine entfernte Mitgliedschaft erhalten, geht der Nachweis mit der Mitgliedschaft verloren. Ein Konto vermerkt höchstens 20 Organisationen: Sind schon offene Einladungen von 20 anderen vermerkt, fällt die am längsten vermerkte weg, um Platz für die neue zu schaffen.

Eine `suspended`- oder `removed`-Zeile behält auf all diesen Wegen ihren Status: Die Annahme setzt darauf `JoinedAt` und ändert sonst nichts.

### Verifizierte Domains und automatische Mitgliedschaft {#verified-domains-and-automatic-membership}

`Organization.Domains` enthält die E-Mail-Domains, die die Organisation beansprucht hat, jede als `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`, dazu die Angaben, die die [erneute Prüfung](#re-checking-a-verified-domain) führt (`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`). Wann die erneute Prüfung die fehlerfreien Ansprüche zuletzt abgefragt hat, ist ein einziges Datum der ganzen Organisation, `Organization.DomainsCheckedAt`. `Domain` wird in Kleinbuchstaben, ohne umgebende Leerzeichen und ohne abschließenden Punkt gespeichert. Die Admin-API speichert den Anspruch, weist die Kontrolle über einen DNS-TXT-Eintrag mit dem `VerificationToken` nach und setzt `VerifiedAt` ([Domain-Verifizierung](#domain-verification)). Der Eintrag muss veröffentlicht bleiben, denn er wird [erneut geprüft](#re-checking-a-verified-domain). Ein Host mit eigenem Nachweis kann die Domain mit `"verified": true` als verifiziert eintragen; das setzt `VerifiedAt` ohne DNS-Prüfung und behält kein `VerificationToken`, sodass nach keinem Eintrag gesucht wird. Ein Host, der `VerifiedAt` selbst setzt, lässt `VerificationToken` aus demselben Grund leer.

`Organization.AllowAutoMembership` (standardmäßig aus) lässt einen Benutzer ohne Einladung beitreten. Wenn die Organisation **explizit** ausgewählt ist (ein mitgeführter Refresh-Grant, der Parameter `organization`, eine organisationsbezogene Verbindung oder ein Client, der auf genau diese Organisation beschränkt ist) und der Benutzer keine aktive Mitgliedschaft hat, wird er Mitglied, wenn **alle** folgenden Bedingungen erfüllt sind:

- die Organisation ist aktiviert und `AllowAutoMembership` ist eingeschaltet,
- `AuthUser.EmailConfirmed` ist true,
- der Teil der E-Mail-Adresse nach dem letzten `@`, in Kleinbuchstaben, ist **genau** gleich einer Domain, bei der `VerifiedAt` gesetzt und `LapsedAt` nicht gesetzt ist. Eine verifizierte `acme.com` lässt `user@eu.acme.com` nicht zu.

`EmailConfirmed` zählt unabhängig davon, wie und wann die Adresse bestätigt wurde: Auch ein früher bestätigtes Konto qualifiziert sich, ebenso eines, das durch eine Anmeldung über eine andere Verbindung bestätigt wurde, bevor die Organisation die Domain verifiziert hat.

Eine fehlende Zeile wird als `active` ohne Rollen angelegt; eine `invited`-Zeile wird hochgestuft; eine `suspended`- oder `removed`-Zeile wird nie angefasst. Das gilt bei der Autorisierung und bei jedem Refresh: Solange das Flag eingeschaltet ist, hält das Löschen der Zeile eines Mitglieds, das die Voraussetzungen erfüllt, es nicht draußen (es tritt beim nächsten Token erneut bei); sperren Sie es stattdessen. Eine Organisation, die nur über `AuthUser.OrganizationId` geerbt ist, führt nie zu einem automatischen Beitritt. Jeder automatische Beitritt wird auf Stufe Information protokolliert.

Bei einer eigenen Anmeldung der Person (Autorisierung oder ein von ihr bestätigtes Gerät) nimmt dies ihre [Einladung](#invitations) zur Organisation an, auch wenn die Zeile bereits `active` ist. Ein Refresh und ein Token, das ein Administrator anfordert, melden niemanden an: Eine `invited`-Zeile wird weiterhin hochgestuft, ohne `JoinedAt`, und die Einladung bleibt offen, bis die Person sich anmeldet.

### Mitgliedschaft über ein SCIM-Token {#membership-from-a-scim-token}

Ein mit `organizationId` erzeugtes SCIM-Token stempelt diesen Wert als `org_id` auf jeden Benutzer, den es anlegt. `POST /api/v1/scim/tokens` weist eine `organizationId`, die keine Organisation bezeichnet, mit `400 unknown_organization` ab (eine fehlerhaft geformte mit `400 invalid_request`), genau wie eine SSO-Verbindung; ein über die Admin-API erzeugtes Token trägt also nie eine Kennzeichnung, die keine Organisation auflistet. Bezeichnet die ID eine Organisation, schreibt das Anlegen außerdem eine `active`-Mitgliedschaft ohne Rollen und protokolliert `scim.organization_member_added` im Audit-Log. Ein Token, das bereits eine ID trägt, die nichts bezeichnet, bleibt eine bloße Kennzeichnung. Nur beim Anlegen: Eine spätere Synchronisierung kennzeichnet nicht neu und fügt keine Mitglieder hinzu. Siehe [SCIM](scim#tagging-a-connectors-users-with-an-organization).

Ein solches Token ist nicht auf die Organisation beschränkt. Ein [organisationsbezogener](scim#organization-scoped-scim) Berechtigungsnachweis ist es, und er provisioniert ihre Mitglieder und Gruppen.

### Auflisten und Löschen {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` und `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` liefern eine Seite (`Items` und einen opaken `NextCursor`, auf der letzten Seite null). `limit` wird auf 1..200 begrenzt, und ein fehlerhafter Cursor löst `ArgumentException` aus. Der Cursor ist schlüsselbasiert (Keyset), sodass eine zwischen zwei Lesevorgängen hinzugefügte oder entfernte Zeile nie eine Seite verschiebt oder wiederholt. Beide haben Standardimplementierungen auf Basis der nicht paginierten Auflistungen, sodass ein eigener Store weiterhin kompiliert; die Azure-Table-Stores überschreiben sie mit einer serverseitigen Bereichsabfrage.

Das Löschen eines Benutzers über das Admin-`DELETE /api/v1/profile/{userId}`, das SCIM-`DELETE /scim/v2/Users/{id}` eines client-bezogenen Tokens oder den SCIM-Reclaim-Pfad löscht auch jede Mitgliedschaft, die er hält (`AccountArtefactPurge.PurgeAsync` mit einem `IOrganizationMembershipStore`; die Überladung mit drei Stores entfernt keine). Ein Host mit eigenem Löschpfad muss den Mitgliedschafts-Store ebenfalls übergeben, sonst listen Organisationen das gelöschte Mitglied weiterhin auf.

## Organisationen über HTTP verwalten {#administering-over-http}

Die Admin-API (`AdminApi:Enabled`, der Admin-Scope) verwaltet Organisationen, Mitgliedschaften, Domains und Einladungen. Die Seite [Admin-API](admin-api#organizations) nennt jede Anfrage, jeden Erfolgsstatus und jeden Fehlercode; in Kürze:

| Routen | Zweck |
|---|---|
| `GET /api/v1/organizations`, `POST /api/v1/organizations` | Auflisten (paginiert) und Anlegen |
| `GET /api/v1/organizations/{idOrSlug}`, `PUT /api/v1/organizations/{id}`, `DELETE /api/v1/organizations/{id}` | Lesen, Aktualisieren, Löschen (die Mitglieder, die SCIM-Gruppen der Organisation und ihre organisationsbezogenen SCIM-Tokens werden mitgelöscht) |
| `GET /api/v1/organizations/{id}/members`, `POST /api/v1/organizations/{id}/members`, `PUT /api/v1/organizations/{id}/members/{userId}`, `DELETE /api/v1/organizations/{id}/members/{userId}` | Auflisten, Hinzufügen, Status und Rollen ändern, Entfernen |
| `POST /api/v1/organizations/{id}/domains`, `POST /api/v1/organizations/{id}/domains/{domain}/verify`, `DELETE /api/v1/organizations/{id}/domains/{domain}` | Eine E-Mail-Domain beanspruchen, nachweisen und freigeben |
| `GET /api/v1/organizations/{id}/events` | Die aufgezeichneten [Ereignisse](#organization-events) der Organisation, neueste zuerst (404, solange Ereignisse nicht aktiviert sind) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | Die Anmelderegeln der Organisation lesen, setzen und löschen |
| `GET /api/v1/organizations/{id}/scim`, `PUT /api/v1/organizations/{id}/scim`, `DELETE /api/v1/organizations/{id}/scim` | Die [SCIM-Einstellungen](admin-api#scim-settings) der Organisation lesen, setzen und löschen |
| `POST /api/v1/organizations/backfill` | Alte `OrganizationId`-Werte in Organisationen überführen |
| `GET /api/v1/profile/{userId}/organizations` | Die Organisationen, denen ein Benutzer angehört |
| `POST /api/v1/profile/invite`, `POST /api/v1/profile/{userId}/resend-invite` | Jemanden per E-Mail einladen, die Einladung erneut senden |

Bei den SQL-, DynamoDB- und Azure-Table-Stores der Bibliothek antwortet eine Änderung, die sich mit dem Löschen der Organisation überschneidet, mit `404 organization_not_found`: Sie schreibt die Organisation nicht zurück.

Eine Organisation, die gelöscht wird, während gerade jemand zu ihr hinzugefügt wird, behält niemanden. Die Mitglieder-API, eine Einladung, ein SCIM-Anlegen, die automatische Mitgliedschaft, die eigene SSO-Verbindung der Organisation und der Backfill lesen die Organisation jeweils erneut, sobald die Zeile geschrieben ist, und nehmen die Zeile zurück, wenn die Organisation nicht mehr da ist. Die Mitglieder-API und eine Einladung antworten dann mit `404 organization_not_found`, und die Einladung entfernt das Konto, das sie angelegt hat. Das Verzeichnis einer Organisation erhält `404`. Wo die automatische Mitgliedschaft gerade jemanden aufnahm, wird die Anfrage beantwortet wie für eine Organisation, die es nicht gibt. Das SCIM-Anlegen eines client-gebundenen Tokens legt das Konto trotzdem an, ohne die Organisation. Der Backfill zählt die Mitgliedschaft nicht. Eine Anmeldung über die eigene Verbindung der Organisation wird abgeschlossen, aber die Sitzung bleibt an diese Organisation gebunden: Die Autorisierung lehnt sie mit `access_denied` ab, wie bei jeder Sitzung, deren Organisation der Verbindung nicht mehr existiert. Dasselbe gilt für eine Verbindung, die noch eine früher gelöschte Organisation nennt, was ebenfalls keine Mitgliedschaft zurücklässt.

Ein Fehler wird als `{ "error": "<code>", "error_description": "..." }` beantwortet, mit `400` (ungültige Eingabe), `404` (nicht gefunden), `409` (Konflikt) oder `502` (`invite_email_failed`). Eine Organisation ist ein einziges gespeichertes Element, Domains, Metadaten und Branding eingeschlossen; eine, die größer ist, als der Speicheranbieter fasst (bei Azure Tables 64 KiB in einer Eigenschaft oder 1 MiB insgesamt; bei DynamoDB 400 KB), ergibt daher `400 organization_too_large`.

## Domain-Verifizierung {#domain-verification}

`POST /api/v1/organizations/{id}/domains` mit `{ "domain": "acme.com" }` beansprucht die Domain (zunächst unverifiziert) und antwortet mit `201` und dem zu veröffentlichenden Eintrag: `recordName` (`_authagonal-org.acme.com`) und `recordValue` (`authagonal-org-verify=<token>`). Das Token besteht aus 256 Zufallsbits, eines pro Anspruch. Veröffentlichen Sie einen TXT-Eintrag unter diesem Namen mit genau diesem Wert und rufen Sie dann `POST /api/v1/organizations/{id}/domains/acme.com/verify` auf.

Ein Treffer setzt `VerifiedAt` und schreibt `organization.domain_verified`. Ein Fehlschlag ist `409 verification_failed`, nie ein `200` mit `verified: false`; seine Beschreibung nennt Namen und Wert des zu veröffentlichenden Eintrags und was dort gefunden wurde. Eine bereits verifizierte Domain wird unverändert zurückgegeben, es sei denn, sie ist verfallen: Dann wird der Eintrag erneut abgefragt, und ein Treffer hebt den Verfall auf und schreibt `organization.domain_recovered`. Eine Domain gehört höchstens einer Organisation, verifiziert oder nicht (`domain_taken`). Das Entfernen einer Domain beendet künftige automatische Beitritte und wirft niemanden hinaus.

Der DNS-Zugriff läuft über `ITxtResolver` (`Authagonal.Core.Services`): `ResolveTxtAsync(name, ct)` liefert die unter einem Namen veröffentlichten TXT-Werte, eine leere Liste, wenn die Server des Namens antworten, dass es keine gibt, und löst eine Ausnahme aus, wenn die Abfrage fehlschlägt (gemeldet als `verification_failed`; der Text der Ausnahme selbst wird nie zurückgegeben). Der Standard liest echtes DNS über DnsClient und fügt die Zeichenketten eines Eintrags zu einem Wert zusammen. Er wird mit `TryAdd` registriert; ein Resolver, den Sie vor `AddAuthagonal()` registrieren (ein interner, DNS-over-HTTPS), hat also Vorrang. Ein eigener Resolver darf selbst nichts zwischenspeichern: Jeder Aufruf muss das DNS fragen, sonst wird ein inzwischen entfernter Eintrag weiter gefunden.

### Erneute Prüfung einer verifizierten Domain {#re-checking-a-verified-domain}

Eine Domain kann den Inhaber wechseln, deshalb gilt der Nachweis nicht für immer. Etwa einmal am Tag fragt der Server den Eintrag jeder verifizierten Domain erneut ab. Eine Domain ist fehlerfrei, solange sie weder verfehlt noch verfallen ist. Die fehlerfreien Domains einer Organisation, die kein eigenes `lastConfirmedAt` tragen (siehe unten), werden gemeinsam abgefragt: Ist eine davon fällig, werden alle im selben Lauf abgefragt. Eine fehlerfreie Domain, die eines trägt, wird nach diesem Datum fällig und macht keine andere fällig. Eine fehlende oder verfallene Domain wird nach ihrem eigenen letzten Fehltreffer fällig. Eine Abfrage endet auf eine von drei Arten:

- **Gefunden**: Der Eintrag ist mit dem Token des Anspruchs vorhanden. An eine fehlerfreie Domain ohne eigenes Datum wird nichts geschrieben: Sind die Abfragen der Organisation abgeschlossen, setzt ein einziger Schreibvorgang deren `DomainsCheckedAt` auf den Zeitpunkt, zu dem sie begonnen haben; ein Tag fehlerfreier Prüfungen ist also ein Schreibvorgang für die Organisation, wie viele Domains sie auch hat. Eine fehlerfreie Domain, deren Prüfung nicht abgeschlossen wurde (eine fehlgeschlagene Abfrage, die nicht gezählt wurde, oder ein Speicher, der einen Fehler meldete), hält diesen Schreibvorgang nicht auf: Er gibt ihr ein eigenes `LastConfirmedAt`, das Datum, das sie vorher anzeigte, und sie wird für sich erneut abgefragt, sobald sie nach diesem Datum fällig ist, in der Regel also im nächsten Lauf. Hat die Zeile der Organisation keinen Platz für diese Daten, wird `DomainsCheckedAt` ohne sie geschrieben, und eine solche Domain gilt dann als zum Zeitpunkt des Laufs bestätigt. Wurden mehr als zehn Prüfungen einer Organisation nicht abgeschlossen, dann versagt der Resolver oder der Speicher: Es wird nichts geschrieben, und der nächste Lauf fragt alle erneut ab. Ebenso wird nichts geschrieben, wenn kein Eintrag gefunden wurde, mit einer Ausnahme: Wurde jede Prüfung abgeschlossen und fand ein Fehltreffer keinen Platz in der Zeile der Organisation, wird `DomainsCheckedAt` trotzdem geschrieben, damit diejenigen dieser Domains, die kein eigenes `lastConfirmedAt` tragen, nicht bei jedem Sweep erneut abgefragt werden. Trägt jede fehlerfreie Domain ein eigenes Datum, erfolgt dieser Schreibvorgang nicht. Bei einer Domain, die verfehlt worden oder verfallen war, werden die Fehltreffer gelöscht, und sie erhält ein `LastConfirmedAt`, das beim nächsten Schreiben von `DomainsCheckedAt` entfällt, dessen Lauf ihren Eintrag findet. Ein Lauf, der in einer Organisation, die auch fehlerfreie Domains ohne eigenes Datum hat, nur Domains mit eigenem Datum abfragt, lässt `DomainsCheckedAt` unverändert und datiert die gefundenen.
- **Fehlt**: Das DNS antwortet, dass der Name nicht existiert, dass er keinen TXT-Eintrag hat oder dass keiner seiner Einträge das Token enthält. Auch eine fehlgeschlagene Abfrage kann als Fehltreffer zählen (siehe unten). Beim ersten Mal wird `FirstMissedAt` gesetzt und am Anspruch als `LastConfirmedAt` festgehalten, wann der Eintrag zuletzt gefunden wurde (sofern der Datensatz der Organisation dafür Platz hat); `MissedChecks` zählt die Fehltreffer. Die Domain **verfällt** (`LapsedAt`), sobald der Eintrag während der gesamten Karenzzeit (standardmäßig 7 Tage) gefehlt hat und mindestens drei Prüfungen ihn nicht gefunden haben. Die Frist wird von `FirstMissedAt` bis zu einer späteren Prüfung gemessen, die den Eintrag ebenfalls nicht findet, und nur über Prüfungen, die nicht weiter auseinanderliegen als die Frist oder, wenn das länger ist, als das Doppelte von `IntervalHours`: Liegt der letzte Fehlschlag länger zurück, beginnen `FirstMissedAt` und `MissedChecks` neu. Liegen die Prüfungen einer Domain also weiter auseinander als beides, weil ein Lauf für die Zahl der Domains zu wenige erfasst, verfällt nichts: Erhöhen Sie `Organizations:DomainRecheck:MaxLookupsPerRun` oder die Frist. Mit dem Standardwert für `SweepIntervalMinutes` und genügend Abfragen je Lauf verfällt eine Domain, deren Eintrag fehlt, innerhalb der Karenzzeit zuzüglich etwa zweier Intervalle und eines Sweeps je Prüfung nach dem ersten Fehltreffer; drei Prüfungen müssen ihn verfehlt haben, wie kurz die Karenzzeit auch ist. Mit `GraceDays` `0` lassen drei Fehlschläge die Domain verfallen, wie weit sie auch auseinanderliegen.
- **Fehlgeschlagen**: Zeitüberschreitung, `SERVFAIL`, `REFUSED`, kein Resolver, ein Verweis (Referral) oder alles andere, was nichts über den Namen aussagt. Der Server fragt dann einen Kontrollnamen ab, `Organizations:DomainRecheck:ControlName` (standardmäßig `example.com`), den kein Anspruchsteller kontrolliert. Wird der Kontrollname beantwortet, funktioniert das DNS des Servers und nur der Name dieser Domain schlägt fehl: Die Prüfung zählt als Fehltreffer, mit derselben Karenzzeit und denselben Audit-Einträgen. Schlägt auch die Kontrollabfrage fehl, ändert sich nichts und die Domain bleibt fällig, sodass ein späterer Lauf sie erneut prüft. Dafür gibt es keine zeitliche Grenze: Solange der Kontrollname nicht beantwortet werden kann, wird eine fehlgeschlagene Abfrage nie gezählt und keine Domain verfällt dadurch, wie lange es auch dauert, und jeder Lauf protokolliert für jede solche Domain eine Warnung. Ein Server, der keine DNS-Abfragen stellen kann, lässt also nie eine Domain verfallen, und der Inhaber einer Domain kann einen alten Nachweis nicht am Leben halten, indem er die Abfrage scheitern lässt. Das Letzte gilt nur, wenn der Resolver einen abgelaufenen Eintrag irgendwann nicht mehr ausliefert: Einer, der abgelaufene Einträge ohne Grenze ausliefert, antwortet bei scheiternder Abfrage weiter mit dem alten Eintrag, und dieser wird dann gefunden.

Über eine verfallene Domain tritt niemand mehr automatisch allein aufgrund seiner Adresse bei, und das Verzeichnis der Organisation nimmt niemanden neu auf, dessen `userName` in ihr oder in einer ihrer Subdomains liegt (eine eigens verifizierte Subdomain wird nach ihrem eigenen Anspruch beurteilt). Bei einem `POST` gilt diese Regel nicht für die Adresse in `emails`: Legt er ein Konto mit einer Adresse an, die in einer verfallenen Domain oder außerhalb der verifizierten Domains der Organisation liegt, bleibt diese Adresse unbestätigt, sofern keine Provisionierungs-App mit `emailVerified` antwortet. Ein `PUT` oder `PATCH` mit `active: true` für jemanden, der noch kein aktives oder gesperrtes Mitglied ist, wendet die Regel dagegen auch auf die aktuelle Adresse des Kontos an (siehe [SCIM](scim#organization-scoped-scim)). Die eigenen OIDC- und SAML-Verbindungen der Organisation nehmen weiterhin wie bisher Mitglieder auf, ob die Anmelderegeln sie an einen Mandanten oder eine gehostete Domain binden oder nicht. Die Organisation behält, was sie hat: Sie hält die Domain weiterhin, sodass keine andere Organisation sie beanspruchen kann, `VerifiedAt` bleibt erhalten, und der Verfall allein nimmt bestehenden Mitgliedern nichts: Ihre Sitzungen und Mitgliedschaften bleiben bestehen (was eine spätere Adressänderung oder Anmeldung noch treffen kann, sagen die nächsten beiden Absätze). Wird der Eintrag wieder veröffentlicht, hebt die nächste Prüfung den Verfall auf, oder sofort `POST /api/v1/organizations/{id}/domains/{domain}/verify`. Das SCIM-Token der Organisation lehnt es ab, per `POST` oder per `active: true` einen Benutzer hinzuzufügen, dessen `userName` in der Domain liegt und der noch kein aktives oder gesperrtes Mitglied ist, nimmt kein Konto von anderswo über eine Adresse in ihr auf und bestätigt eine solche Adresse nicht. Ein Mitglied, das das Verzeichnis noch nicht benannt hat, wird mit ihm verknüpft. [Anmelderegeln](#sign-in-rules) für die Domain gelten weiterhin.

Versetzt ein Verzeichnis ein Mitglied auf eine andere Adresse in der verfallenen Domain (eine neue E-Mail oder ein neuer `userName`, wo der alte die E-Mail war), bleibt diese Adresse unbestätigt, weil nichts für sie bürgt, auch wenn die alte Adresse bestätigt war. Wie nach jedem [Wechsel der Adresse](scim#a-change-of-address) durch ein Verzeichnis öffnet nichts, was das Konto hatte, es, bis die neue Adresse nachgewiesen ist: Die Anmeldung per Passwort antwortet mit `403 address_changed`. Eine Unternehmensanmeldung, die das Konto schon hat, kann sie nachweisen, und die Adresse bleibt unbestätigt. Wo der Server zur Anmeldung eine bestätigte Adresse verlangt, was er standardmäßig tut, antwortet die Anmeldung per Passwort dann mit `403 email_not_confirmed`, bis die Adresse bestätigt ist; das leistet ein an sie gesendeter Link zum Zurücksetzen des Passworts. Eine erste Anmeldung über eine Anmeldung, die das Konto nicht hatte, behandelt es wie eines, das seine E-Mail nie bestätigt hat: Seine Anmeldemethoden [beginnen von vorn](self-service-sso#adopting-an-account-that-never-confirmed-its-email).

Die eigene SSO-Verbindung der Organisation übernimmt aufgrund einer verfallenen Domain kein [Konto mehr, das einer anderen Organisation gehört](self-service-sso#an-account-that-belongs-to-another-organization). Ein Mitglied zweier Organisationen, dessen OIDC-Subject oder SAML-NameID sich ändert, wird daher von der Verbindung dieser Organisation abgewiesen, solange die Domain verfallen ist, und zugelassen, solange sie verifiziert ist. Das trifft auch die eigenen Mitglieder der Organisation: Ein aktives Mitglied, das zugleich einer anderen Organisation gehört und sich noch nie über die Verbindung angemeldet hat, wird mit `access_denied` abgelehnt. Erlaubt eine [Anmelderegel](#sign-in-rules) für die Domain nur diese Verbindung, werden auch die Anmeldung per Passwort und das Zurücksetzen des Passworts abgelehnt, sodass sich das Mitglied erst wieder anmelden kann, wenn der Eintrag erneut gefunden wird oder ein Administrator das Konto verknüpft ([`POST /api/v1/profile/{userId}/identities`](admin-api)). Ein solches Mitglied, dessen Adresse sein Verzeichnis geändert hat, wird auch mit einer Anmeldung abgelehnt, die das Konto schon hat, bis die Adresse auf anderem Weg [nachgewiesen](scim#a-change-of-address) ist. Ein `PUT` oder `PATCH` aus ihrem Verzeichnis, das jemanden aktiviert, dessen Anlegen nie abgeschlossen wurde, wird wie ein Anlegen mit `400 invalidValue` abgelehnt.

**Bekannte Einschränkung.** In den DynamoDB- und Azure-Table-Stores ist eine Organisation ein einziges Element mit einer Größenbegrenzung. Eine Organisation, die so nah an dieser Grenze gespeichert ist, dass nicht einmal die kleinste Form eines Fehltreffers passt (siehe unten), verzeichnet keinen Fehltreffer und verfällt nicht: Jeder Lauf, der eine solche Domain abfragt, protokolliert eine Warnung, dass kein Platz ist. Verkleinern Sie die Organisation, dann verzeichnet ein späterer Lauf ihn.

Das Token ist öffentlich, solange der Eintrag veröffentlicht ist; das ist eine Grenze jedes DNS-Nachweises. Ein späterer Inhaber der Domain, der es notiert hat, kann es erneut veröffentlichen: Der Eintrag wird dann gefunden, was auch einen Verfall aufhebt. Wird die Domain aus der Organisation entfernt, endet der Anspruch endgültig, denn ein neuer Anspruch erhält ein neues Token. Auch ein rekursiver Resolver kann weiter aus seinem Cache antworten, bis die TTL des Eintrags abläuft, sodass ein entfernter Eintrag so lange noch gefunden werden kann. Auch ein Resolver, der abgelaufene Einträge ausliefert, antwortet über die TTL hinaus, und ohne Grenze dafür kann ein alter Eintrag dauerhaft gefunden werden: Der vom Server verwendete Resolver muss das begrenzen.

Der erste Fehltreffer und der Verfall werden jeweils als Warnung protokolliert und auditiert (`organization.domain_missed`, `organization.domain_lapsed`); wird der Eintrag wiedergefunden, wird `organization.domain_recovered` geschrieben. Die Admin-API liefert zur Domain `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks` und `lapsedAt` sowie `domainsCheckedAt` der Organisation. `lastConfirmedAt` ist der Zeitpunkt, zu dem der Eintrag zuletzt gefunden wurde. Ein Datum, das der Anspruch selbst trägt, gibt ihn an, was auch immer `domainsCheckedAt` sagt; eine fehlerfreie Domain ohne eigenes Datum zeigt das `domainsCheckedAt` der Organisation oder, wenn später, ihr `verifiedAt`. Ein Anspruch, den ein Administrator mit `"verified": true` angelegt hat, hat kein Verifizierungstoken, wird nie abgefragt und zeigt `null`. `verified` bleibt bei einer verfallenen Domain `true`. Jede Prüfung, die nicht abgeschlossen werden konnte, wird als Warnung protokolliert, mit der Organisation der Domain und dem Zeitpunkt der letzten Bestätigung. Ein gefundener Eintrag braucht keinen Platz im Datensatz der Organisation, das Festhalten eines Fehltreffers aber schon. Ein Fehltreffer oder Verfall, der nicht passt, wird noch einmal in seiner kleinsten Form geschrieben: ein Fehltreffer ohne `lastConfirmedAt` und ein Verfall nur als `lapsedAt` und `lastMissedAt`, ohne `firstMissedAt`, `missedChecks` und `lastConfirmedAt`. Dieser Verfall braucht weniger Platz als der zuvor festgehaltene Fehltreffer, sodass eine Domain, deren Fehltreffer festgehalten wurde, auch verfallen kann. Passt nicht einmal die kleinste Form eines Fehltreffers, wird er nicht festgehalten, und die Domain verfällt erst, wenn wieder Platz ist. Ihr `lastConfirmedAt` bleibt beim eigenen Datum, wo der Anspruch eines trägt; wo er keines trägt, gilt sie weiter als zum `domainsCheckedAt` der Organisation bestätigt, obwohl ihr Eintrag nicht gefunden wurde. Jeder Lauf warnt mit ihrem Namen vor bis zu zehn Domains einer Organisation, deren Fehltreffer er nicht festhalten konnte, und sagt dann, wie viele es noch sind. Ist nicht einmal für `DomainsCheckedAt` Platz, wird das in einer Warnung gemeldet, und die Domains werden bei jedem Lauf erneut abgefragt. Entfernen Sie Domains, die nicht mehr gebraucht werden. Eine Änderung durch einen Administrator speichert die Organisation so, wie er sie gelesen hat; eine Änderung, während eine Prüfung oder ein `verify` festgehalten wird, kann das gerade Festgehaltene daher rückgängig machen: Das Ergebnis einer Prüfung hält die nächste Prüfung erneut fest. Ein erstes `verify`, das eine Änderung rückgängig gemacht hat, lässt den Anspruch unverifiziert, und einen unverifizierten Anspruch prüft keine Prüfung: Rufen Sie `verify` erneut auf.

Erneut geprüft wird nur ein Anspruch, der sowohl `VerifiedAt` als auch ein `VerificationToken` hat. Hat ein Host `VerifiedAt` selbst auf einem Anspruch mit Token gesetzt, wird dieser wie jeder andere geprüft: Entfernen Sie das Token oder schalten Sie die erneute Prüfung ab. In den SQL-, DynamoDB- und Azure-Table-Speichern wird eine Organisationszeile, die sich nicht lesen lässt, übersprungen und protokolliert, und ihre Domains werden erst wieder geprüft, wenn sie repariert ist.

**Nach dem Upgrade.** Die erneute Prüfung ist standardmäßig eingeschaltet. Ein von einer früheren Version verifizierter Anspruch gilt als zuletzt bei `VerifiedAt` bestätigt und wird daher bald nach dem ersten Start abgefragt. Wurde sein TXT-Eintrag inzwischen gelöscht, nimmt die Domain etwa eine Woche später keine neuen Mitglieder mehr automatisch auf. Zum Wiederherstellen veröffentlichen Sie den Eintrag erneut (die Admin-API nennt `recordName` und `recordValue` der Domain). Zum Abschalten setzen Sie `Organizations:DomainRecheck:Enabled` auf `false`; eine bereits verfallene Domain bleibt verfallen, bis sie erneut verifiziert wird. Die übrigen Einstellungen stehen unter [Konfiguration](configuration#verified-domain-re-check).

**Wer sie ausführt.** `AddAuthagonal` führt die erneute Prüfung als Hosted Service auf dem Cluster-Leader aus. Ein Host auf Basis von `AddAuthagonalCore`, etwa ein mandantenfähiger, erhält den Dienst nicht: Rufen Sie `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` auf einem Knoten im Scope jedes Mandanten auf und geben Sie dessen `NextCursor` beim nächsten Aufruf für diesen Mandanten wieder mit.

Antwortet der Resolver des Servers, ein Name existiere nicht, obwohl er ihn nur nicht bedient (Split-Horizon- oder filterndes DNS), zählt das als Fehltreffer: Registrieren Sie einen eigenen `ITxtResolver` oder schalten Sie die erneute Prüfung ab. Der Kontrollname muss einer sein, dessen Abfrage immer dann fehlschlägt, wenn der Server das DNS nicht erreicht, in dem die beanspruchten Domains liegen. Ändern Sie `Organizations:DomainRecheck:ControlName` nur, wenn der Resolver des Servers für die beanspruchten Domains antwortet, für `example.com` aber nicht. Ein Name, den nur ein interner Resolver bedient, würde beantwortet, während jede öffentliche Domain fehlschlägt, und diese Domains würden verfallen.

Während eines Rolling Upgrades verwirft ein älterer Knoten beim Speichern einer Organisation die neuen Felder. Die Karenzzeit beginnt dann von vorn, und eine verfallene Domain nimmt wieder Mitglieder auf, bis sie erneut verfällt. Ältere Knoten beachten einen Verfall nicht.

**Verifiziert ohne DNS-Nachweis.** Ein Host, der selbst über einen Nachweis für eine Domain verfügt oder verifizierte Domains aus einem anderen System übernimmt, überspringt den TXT-Eintrag: `POST /api/v1/organizations/{id}/domains` mit `{ "domain": "acme.com", "verified": true }` trägt den Anspruch sofort als verifiziert ein, bei einem neuen Anspruch wie bei einem bestehenden unverifizierten, und setzt `VerifiedAt`. Die Domain einer anderen Organisation bleibt `409 domain_taken`, und ohne das Flag bleibt ein Anspruch unverifiziert. Die Audit-Zeile ist `organization.domain_added` (neuer Anspruch) oder `organization.domain_verified` (bestehender Anspruch); ihr Detail endet auf `proof=none`. Der Anspruch behält kein Verifizierungstoken: Es gibt keinen Eintrag zu veröffentlichen, und die erneute Prüfung lässt ihn unberührt. Ein bereits verifizierter Anspruch behält sein Token und wird weiterhin geprüft, und `"verified": true` hebt einen Verfall nicht auf. Bei einem Anspruch ohne Token ist `recordValue` eine leere Zeichenfolge; `verify` gibt einem solchen Anspruch, der unverifiziert oder verfallen ist, zuerst ein Token und antwortet mit `409 verification_failed` samt dem zu veröffentlichenden Eintrag.

### Was eine verifizierte Domain für Single Sign-On bedeutet {#what-a-verified-domain-means-for-single-sign-on}

Eine verifizierte Domain wird von ihrer Organisation gehalten. Eine SSO-Verbindung, die zu einer **anderen**
Organisation gehört, kann an dieser Domain weder ein Konto übernehmen noch eines anlegen. Eine Verbindung auf
Mandantenebene, deren `AllowedDomains` die Domain aufführen, übernimmt ein bestehendes Konto und legt ein bestätigtes
an. Eine Verbindung auf Mandantenebene ohne `AllowedDomains` übernimmt dort kein Konto und legt einen unbekannten
Benutzer mit unbestätigter E-Mail-Adresse an. Ein Konto, das bereits mit einem Upstream-Subjekt verknüpft ist, wird
nicht erneut beurteilt, solange kein [Wechsel der Adresse](scim#a-change-of-address) durch ein Verzeichnis unnachgewiesen ist. Die vollständige Regel steht in
[Domains, die eine Organisation verifiziert hat](self-service-sso#domains-an-organization-has-verified).

Eine Domain, die keine Organisation verifiziert hat, ist nicht geschützt: Sie zu beanspruchen, ohne sie zu
verifizieren, ändert nichts daran, welche Verbindungen für sie sprechen dürfen. Die eigene Verbindung einer Organisation übernimmt dort dennoch kein
[Konto, das einer anderen Organisation gehört](self-service-sso#an-account-that-belongs-to-another-organization).

## Backfill {#backfill}

Vor den Organisationen war `AuthUser.OrganizationId` Freitext. `POST /api/v1/organizations/backfill` gruppiert die Benutzer nach genau dieser Zeichenkette und legt für jeden verschiedenen Wert eine Organisation an, mit einer `active`-Mitgliedschaft (ohne Rollen) für jeden Benutzer. Der Slug ist der Wert in Kleinbuchstaben, wobei jede Folge anderer Zeichen zu einem Bindestrich zusammengezogen wird (bei einer Kollision `-2`, `-3` und so weiter); der Anzeigename ist der Wert selbst, und die Organisation erhält den Metadatenschlüssel `legacyOrganizationId`. Der Body ist `{ "dryRun": true }`; **ein Probelauf ist der Standard**, auch ganz ohne Body, und schreibt nichts.

Ein erneuter Lauf ist idempotent: Eine bereits für einen Wert gekennzeichnete Organisation wird wiederverwendet, auch nach einer Umbenennung, und ein Benutzer, der schon eine Mitgliedschaft hat, wird in `usersSkipped` gezählt. Die Antwort enthält `dryRun`, `organizationsCreated`, `membershipsCreated`, `usersSkipped`, `organizations` (die ersten 50, je mit `legacyValue`, `slug` und `users`) und `truncated`. Ein Lauf durchsucht höchstens 50.000 Benutzer; `truncated: true` bedeutet, dass er erneut ausgeführt werden muss. Ein echter Lauf schreibt `organization.backfill`.

## Personen einladen {#inviting-people}

`POST /api/v1/profile/invite` nimmt `email` (erforderlich), `firstName`, `lastName`, `locale`, `organizationId` und `organizationRoles` entgegen. Es legt das Konto sofort an, unbestätigt und ohne verwendbares Passwort, und versendet einen Link per E-Mail; die Antwort ist `200` mit `{ "userId", "email" }`. Mit `organizationId` schreibt es außerdem eine `invited`-Mitgliedschaft mit den Rollen, `InvitedByUserId` (der aufrufende Administrator) und `InvitedAt`, und die E-Mail nennt die Organisation und trägt deren Branding ([Branding](branding#organisation-branding-in-invitation-emails)). Alles, was die Organisation betrifft, wird geprüft, bevor das Konto existiert; eine abgelehnte Einladung hinterlässt also keinen verwaisten Benutzer. Eingeladen werden können nur neue Konten: Eine bereits vorhandene Adresse ergibt `409 user_already_exists`, und ein vorhandener Benutzer tritt über `POST /api/v1/organizations/{id}/members` bei.

Der Link enthält einen einmal verwendbaren `password_reset`-Grant mit sieben Tagen Lebensdauer, der vom bestehenden `POST /api/auth/reset-password` eingelöst wird; es gibt keinen zweiten Einlöse-Endpunkt. Das Festlegen des Passworts bestätigt die Adresse und löst `IAuthHook.OnEmailConfirmedAsync` aus; der Aktivierungs-Hook der Bibliothek setzt dann jede `invited`-Mitgliedschaft des Benutzers auf `active` (Rollen, einladende Person und Einladungszeitpunkt bleiben erhalten, `JoinedAt` wird gesetzt) und schreibt `organization.member.joined`, mit dem neuen Mitglied als Akteur. Eine `suspended`- oder `active`-Zeile bleibt unberührt, ein Speicherfehler wird protokolliert und lässt die Bestätigung nie scheitern, und der Hook ist idempotent. Er läuft überall dort, wo die Bibliothek `OnEmailConfirmedAsync` auslöst, welche Hooks Ihr Host auch registriert.

`POST /api/v1/profile/{userId}/resend-invite` erzeugt einen neuen Link und sendet ihn: `404 user_not_found`, `400 already_accepted`, sobald die Adresse bestätigt ist (verwenden Sie stattdessen eine Passwortzurücksetzung; deren E-Mail geht nur an ein Konto, das ein Passwort hat), und `502 invite_email_failed`, wenn der Versand eine Ausnahme auslöst. Ein Konto, dessen [Adresse ein Verzeichnis geändert hat](scim#a-change-of-address), gilt weder als bestätigt noch als angenommen, bis die neue Adresse nachgewiesen ist: Der Link wird gesendet, und was das Konto hatte, wird zuerst entfernt. Wo sich unter der neuen Adresse kein Passwort anmelden kann, weil ihre Domain an eine Verbindung geleitet wird, lautet die Antwort stattdessen `409 address_confirmation_required`, und nichts wird entfernt: [Bestätigen Sie die Adresse](scim#what-an-administrator-can-do). Dieselbe Antwort bekommt jedes noch nicht bestätigte Konto, wo eine [Anmelderegel](#sign-in-rules) für die Domain seiner Adresse das Passwort ausschließt, denn der Link setzt ein Passwort, und das wird dort abgelehnt: Nichts wird entfernt, und nichts wird verschickt. Die erste Einladung ist nachsichtiger: Ein fehlgeschlagener Versand wird protokolliert, und Benutzer und Link existieren, weil die Einladung erneut gesendet werden kann. Eine erneut gesendete Einladung nennt die Organisation, wenn der Benutzer genau eine `invited`-Mitgliedschaft hat. **Vor dem erneuten Senden an eine nie bestätigte Adresse prüfen:** Ist auf dem Konto für seine jetzige Adresse keine Annahme vermerkt, entfernt das erneute Senden zuerst Passwort, externe Anmeldungen, zweite Faktoren, Sitzungen sowie Grants mit Ausnahme der bereits verschickten Passwort- und Einladungslinks, und die Person richtet sie über den neuen Link neu ein. Eine Annahme wird für genau eine Adresse vermerkt, als deren Digest, und zählt nur, solange das Konto diese Adresse hat: Ein auf eine andere Adresse verschobenes Konto muss erneut annehmen, ein zurückverschobenes wird nur dann wieder erkannt, wenn dazwischen nichts für eine andere Adresse vermerkt wurde, denn ein Konto hält nur einen solchen Vermerk. Vermerkt wird sie, wenn ein per E-Mail verschickter Bestätigungs- oder Passwortlink aufgerufen wird (das Annehmen einer Einladung ruft einen auf), wenn ein Administrator die Adresse bestätigt (`POST /api/v1/profile/confirm-email` oder `emailConfirmed: true` an `PUT /api/v1/profile`), bei einer Anmeldung über eine Verbindung, die für die Adresse des Kontos vertrauenswürdig ist (wobei die Anmeldung diese Adresse angibt, der Anbieter nicht `email_verified: false` meldet und die Domain nicht an eine andere Verbindung geleitet wird), und wenn einer bestätigten Adresse dieser Status genommen wird: durch `emailConfirmed: false`, eine Umbenennung durch ein Verzeichnis oder einen Import oder eine Migration. Jemanden zu einer Organisation hinzuzufügen oder eine Mitgliedschaft auf aktiv zu setzen, sagt nichts über die Adresse und vermerkt nichts. Findet ein erneutes Senden, dass währenddessen ein solcher Vermerk angelegt oder die Adresse bestätigt wurde, antwortet es mit `already_accepted` und verschickt nichts. Wer erst nach dem letzten Schreibvorgang des erneuten Sendens auf dem Konto annimmt, behält, womit er angenommen hat, und die E-Mail geht trotzdem raus. Eine bereits begonnene Entfernung wird zu Ende geführt: Ein über einen zugesandten Link gesetztes Passwort bleibt erhalten; eine Anmeldung dagegen, die ihre Annahme erst vermerkt, nachdem das Passwort gelöscht wurde und bevor die externen Anmeldungen entfernt sind, behält keines von beiden, und erneutes Senden der Einladung verschickt dann einen Link und entfernt nichts. Kein früheres Release hat diesen Vermerk geschrieben, ein noch unbestätigtes Konto aus einem früheren Release hat also keinen: Erneutes Senden beginnt es von vorn, und die Person nimmt erneut aus der E-Mail an. Dazu gehört, wer unter v0.32.0 eingeladen wurde und nur durch Anmeldung über die OIDC- oder SAML-Verbindung seiner Organisation angenommen hat, ohne je dem zugesandten Link zu folgen, sofern nicht eine Anmeldung seit dem Upgrade seine Adresse wie oben beschrieben vermerkt hat (eine Anmeldung vermerkt nichts, wenn die Verbindung für die Adresse nicht vertrauenswürdig ist oder der Anbieter eine andere Adresse angibt); ein Konto, das über den Link angenommen hat und dessen Adresse ein Administrator später als unbestätigt gesetzt hat; und ein importiertes oder von einem Administrator angelegtes, nie bestätigtes Konto, selbst wenn es täglich benutzt wird. Soll ein solches Konto behalten, was es hat, senden Sie nicht zuerst erneut: Lassen Sie einen Administrator die Adresse mit `emailConfirmed: true` in `PUT /api/v1/profile` als bestätigt markieren. Wo ein Verzeichnis die Adresse geändert hat, muss dieselbe Anfrage die neue Adresse außerdem als `email` mitsenden. Ein erneutes Senden antwortet dann `already_accepted` und entfernt nichts. Hat das Konto ein Passwort und verbietet keine [Anmelderegel](#sign-in-rules) für die Domain der Adresse ein solches, kann die Person stattdessen das Passwort zurücksetzen; der Link dafür vermerkt die Annahme (bei einem Konto, dessen geänderte Adresse nicht nachgewiesen ist, entfernt das Zurücksetzen, was das Konto hat). Andernfalls wird nichts gesendet. Ein bereits verschickter Einladungslink bleibt nutzbar, solange das Konto die Adresse hat, an die er gesendet wurde.

Die E-Mail läuft über `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)`, ein Standard-Schnittstellenmember, dessen Rumpf die Passwort-zurücksetzen-E-Mail mit dem Annahme-Link sendet; ein Host mit eigenem `IEmailService` liefert also weiterhin einen funktionierenden Link. Überschreiben Sie ihn, um eine eigene Einladung zu versenden. Der eingebaute Versand schreibt die Einladung in der Sprache des einladenden Administrators, sofern die Bibliothek sie mitbringt (das erste erkannte `Accept-Language`, sonst das `locale` der Anfrage), sonst in der Sprache der eingeladenen Person, sonst auf Englisch.

Wohin der Link zeigt, bestimmt `IInviteLinkBuilder` (`Authagonal.Core.Services`): `Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`. Der Standard liefert `{issuer}/accept-invite?p=<token>`, bei einer Organisationseinladung mit `&organization=<slug>`, beides maskiert. Registrieren Sie vor `AddAuthagonal()` einen eigenen (er wird mit `TryAdd` hinzugefügt), um die Seite anderswo auszuliefern, etwa auf der eigenen Domain einer Organisation; Einladung und erneutes Senden erzeugen jeden Link darüber.

## Die Seite zum Annehmen der Einladung {#the-accept-invite-page}

Die Login-App liefert `/accept-invite` im Stammverzeichnis des Hosts aus, außerhalb des Basispfads `/login`, und der SPA-Fallback des Standalone-Servers liefert sie aus. Sie liest das Token aus `p`, fragt zweimal nach einem neuen Passwort, prüft es gegen die Passwortrichtlinie und sendet es an `/api/auth/reset-password`. Trägt der Link `organization`, nennt die Seite diese Organisation: mit ihrem Anzeigenamen, wenn die Boot-Daten des Hosts (`getOrganization()`) dieselbe Organisation enthalten, andernfalls mit dem Slug aus dem Link, was der Standalone-Server anzeigt. Ein Link ohne Token zeigt eine Meldung „ungültig oder abgelaufen“ und kein Formular; ein unbekanntes oder abgelaufenes Token zeigt dieselbe Meldung, sobald das Passwort gesendet wird. Ein vom Server abgelehntes Passwort (`weak_password`) zeigt die Meldung des Servers. Die Texte liegen in allen elf Sprachen vor. Ein Host auf Basis des npm-Pakets importiert `AcceptInvite` aus `@authagonal/login` und bindet es unter `/accept-invite` ein.

## Die Dienste aus dem Code aufrufen {#calling-the-services-from-code}

Die Endpunkte sind dünn: `OrganizationOperations` und `UserInviteOperations` (`Authagonal.Server.Services`, scoped mit `TryAdd` registriert) besitzen jede Regel, jeden Fehlercode und jede Audit-Zeile, sodass eine eigene Oberfläche des Hosts (eine Portal-Route, ein Werkzeug) sie aufrufen und dieselben Zeilen schreiben kann. `OrganizationOperations` bietet `ListPageAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`, `ListMembersPageAsync`, `AddMemberAsync`, `UpdateMemberAsync`, `RemoveMemberAsync`, `AddDomainAsync`, `VerifyDomainAsync`, `RemoveDomainAsync`, `ListUserOrganizationsAsync` und `BackfillAsync`; `UserInviteOperations` bietet `InviteAsync` und `ResendInviteAsync`. `OrganizationScimOperations` bietet `GetSettingsAsync`, `SetSettingsAsync` und `ClearSettingsAsync`. Sie nehmen den Audit-Akteur als Zeichenkette und keinen HTTP-Typ entgegen; wer sie aufrufen darf (wer in eine Organisation einladen darf, wie oft eine Einladung erneut gesendet werden darf), ist Richtlinie des Hosts.

Jede liefert `OperationResult<T>`: `Outcome` (`Ok`, `Invalid`, `NotFound`, `Conflict` oder `Failed`), `Value`, `Error` (der Code), `Message`, `Fields` und `Succeeded`. Die Admin-API bildet die Ergebnisse auf `400`, `404`, `409` und `502` ab. Eine Liste liefert `ResultPage<T>` (`Items` und `NextCursor`). `ListUserOrganizationsAsync` und `BackfillAsync` liefern ihren Wert direkt.

## Anmelderegeln {#sign-in-rules}

Eine Organisation kann festlegen, mit welchen Anmeldemethoden ihre Mitglieder sich anmelden dürfen. Die Regel ist `Organization.SignInRules`; sie wird über HTTP gesetzt ([Admin-API](admin-api#sign-in-rules)) und zusammen mit der Organisation in jedem Speicher abgelegt. Null bedeutet keine Regel: Jede Methode, die der Host anbietet, ist erlaubt, genau wie vor der Einführung der Eigenschaft, und eine davor geschriebene Zeile wird als null gelesen. Ein Host, der keine Regel setzt und keine `registrationDomains` angibt, sieht nirgends eine geänderte Antwort.

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` listet, was erlaubt ist: `password`, `passkey` oder die ID einer OIDC- oder SAML-Verbindung, einer auf Mandantenebene oder einer eigenen der Organisation. Die Microsoft-, Google- und Apple-Anmeldungen des Hosts sind OIDC-Verbindungen und werden daher mit den IDs benannt, die der Host ihnen gegeben hat (`entra` und `google` oben sind nur Beispiele). Mindestens eine ist erforderlich.
- `tenantPins` ordnet einer OIDC-Verbindung aus `methods` die Entra-Mandanten-IDs zu, die sie zulässt: Eine Anmeldung über diese Verbindung gelingt nur, wenn das `tid` des id_token eine davon ist (Groß- und Kleinschreibung wird ignoriert). Mandanten werden in der Regel angegeben und nie nachgeschlagen.
- `hostedDomainPins` listet OIDC-Verbindungen aus `methods`, die nur ein id_token zulassen, dessen `hd` eine der verifizierten Domains der Organisation ist. Ein privates Google-Konto trägt kein `hd` und wird abgelehnt.

Ein Pin liest einen Claim des id_token, daher kann nur eine OIDC-Verbindung einen tragen: Ein Pin auf einer SAML-Verbindung ergibt `400 invalid_pin`. Wird eine Verbindung in eine andere Organisation verschoben, fällt sie faktisch aus der Regel der ersten heraus, und Anmeldungen darüber werden für deren Adressen abgelehnt; richten Sie deshalb zuerst eine neue Regel ein.

### Welche Regel eine Adresse erfasst {#which-rule-holds-an-address}

Eine Adresse wird von der Regel der Organisation erfasst, deren **verifizierte** Domain die längste Übereinstimmung mit der Domain der Adresse ist, wobei die Labels von rechts nach oben durchlaufen werden: `p@eng.acme.com` wird von einer verifizierten `eng.acme.com` erfasst, bevor eine verifizierte `acme.com` greift. Nur eine Organisation mit Regel nimmt teil, eine unverifizierte Domain erfasst niemanden, und eine Regel gilt unabhängig davon, ob die Organisation aktiviert ist. Eine Adresse ohne Regel ist uneingeschränkt.

Jeder Prozess hält einen Schnappschuss der Regeln und verifizierten Domains der Organisationen und baut ihn neu auf, sobald er älter ist als `Cache:SignInRulesCacheSeconds` (Standard `30`, siehe [Konfiguration](configuration)); zwischen zwei Neuaufbauten liest eine Anmeldung also keinen Organisationsspeicher. Ein Schreibzugriff dieses Prozesses auf eine Organisation verwirft den Schnappschuss sofort; eine Änderung einer anderen Instanz zeigt sich innerhalb dieser Zeit. Ein fehlgeschlagener Neuaufbau lässt die Anmeldung scheitern, die ihn brauchte, statt sie gegen keine Regel zu beurteilen.

### Was eine Ablehnung sagt {#what-a-refusal-says}

Eine Methode, die die Regel nicht erlaubt, wird mit dem Code `sign_in_method_not_allowed` und einer `error_description` abgelehnt, die die erlaubten Methoden mit ihrem Anzeigenamen nennt: "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." (die Antwort der API ist englisch). Verbindungen stehen zuerst, dann der Passkey, dann das Passwort. Eine Verbindung, die die Regel erlaubt, deren Token aber nicht aus dem gepinnten Mandanten oder der gepinnten gehosteten Domain stammt (oder gar kein `tid` oder `hd` trägt), wird mit `sign_in_account_not_managed` und "Your organization requires you to sign in with your organization's Acme Entra account." abgelehnt. Die Antworten enthalten `allowedMethods`, und die Login-App zeigt ihre eigene Übersetzung des Codes. Siehe [Auth-API](auth-api#sign-in-rule-refusals).

### Wo eine Regel durchgesetzt wird {#where-a-rule-is-enforced}

| Zugang | Zählt als | Eine Ablehnung ist |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`, nach der Prüfung `sso_required` und vor der Passwortprüfung, sodass ein falsches Passwort dieselbe Antwort erhält wie ein richtiges |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`, nach der Prüfung `sso_required` |
| Der OIDC-Callback | die Verbindung, mit ihren Pins `tid` und `hd` | eine Weiterleitung mit dem Fehler, der die Login-App als `?error=<code>` erreicht (nach `idp_hint`, oder wenn die Anmeldung zur Verbindung einer Organisation geleitet wurde, die Anwendung selbst), bevor ein Just-in-Time-Benutzer angelegt wird |
| Der SAML-ACS | die Verbindung | dieselbe Weiterleitung, bevor ein Benutzer angelegt wird |
| `POST /api/auth/register` | `password` | `409 sso_required` zur Verbindung hin, wenn genau eine externe Methode erlaubt ist, sonst `403` |
| `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` | `password` | `403`, und es wird keine E-Mail gesendet |

Die Regel wird über die Adresse des gespeicherten Benutzers gefunden, sofern es einen gibt, sonst über die Adresse, die die Anmeldung mitbringt; eine Ablehnung hinterlässt nichts: keinen Benutzer, keine Sitzung. Das Zurücksetzen des Passworts wird bei der Einlösung des Tokens geprüft: Ein Link zum Zurücksetzen oder eine Einladung, die vor der Regel verschickt wurde, wird nach ihr abgelehnt, das Passwort bleibt unverändert und das Token wird nicht verbraucht. Die Annahme einer Einladung läuft über das Zurücksetzen des Passworts, daher gilt die Regel auch für Eingeladene.

Eine Regel gilt auch für ein Konto, dessen [geänderte Adresse](scim#a-change-of-address) nicht nachgewiesen ist. Wo sie das Passwort ausschließt, wird kein Link zum Zurücksetzen verschickt, und eine abgelehnte Unternehmens- oder Passkey-Anmeldung lautet `address_changed_contact_admin`: Eine Unternehmensanmeldung weist die Adresse nach, oder ein Administrator bestätigt sie.

### Eine Sitzung wird erneut geprüft {#a-session-is-checked-again}

Eine Sitzung merkt sich, wie sie angemeldet wurde: Ihr Cookie trägt einen Claim `sign_in_method` (`password`, `passkey`, eine Verbindungs-ID oder `urn:authagonal:admin-token` bei einem Token, das ein Administrator ausgestellt hat; eine Verbindung mit der ID `password` oder `passkey` trägt stattdessen `urn:authagonal:connection:password` oder `...:passkey`, was in keiner Liste einer Regel vorkommt, sodass eine Regel sie ablehnt und sie nie als die eingebaute Methode gezählt wird), der nie auf ein Token gelangt. Der MFA-Schritt, der eine Anmeldung abschließt, behält die Methode, die er abschließt; eine Passwort-Anmeldung, die mit TOTP abgeschlossen wird, bleibt also `password`. Ein Cookie aus der Zeit vor dem Claim zählt als die Verbindung seiner `upstream_connection_id`, wenn es eine hat, sonst als `password`.

- **Bei `/connect/authorize`** wird eine Cookie-Sitzung, deren Methode die Regel nicht mehr erlaubt oder deren föderiertes `tid` oder `hd` einen Pin nicht mehr besteht, abgemeldet und als nicht angemeldet behandelt: `login_required` bei `prompt=none`, sonst die Login-App, mit der Adresse des Benutzers als `login_hint`, wenn die Anfrage keinen angab. Eine Sitzung, deren Methode noch besteht, bleibt unberührt. Ein Host, der Authorize aus `Authagonal.Protocol` bedient, erhält dieselbe Antwort von `UserStoreOidcSubjectResolver.ResolveAsync`, das mit `OidcRejection.LoginRequired` ablehnt.
- **Beim Refresh** lehnt `ResolveRefreshAsync` mit `OidcRejection.AccessDenied` ab; das verweigert diesen Refresh (`400 invalid_grant`), ohne den Grant zu widerrufen, sodass die Sitzung zurückkehrt, wenn die Regel die Methode der Sitzung wieder erlaubt. Die Methode reist als `OidcSubject.SignInMethod` im Grant mit, und das föderierte `tid` und `hd`, die die Pins prüfen, reisen daneben als `OidcSubject.SignInTenantId` und `OidcSubject.SignInHostedDomain`; keines davon gelangt je auf ein Token. Ein Device-Grant übernimmt die der freigebenden Sitzung.
- **Bei der Geräte-Freigabe** (`POST /api/auth/device/approve`) wird die freigebende Cookie-Sitzung wie bei `/connect/authorize` geprüft: Eine Sitzung, deren Methode oder Pins nicht mehr bestehen, wird abgemeldet und mit `401 not_authenticated` beantwortet, wie ein Aufrufer ohne Sitzung, und der Device-Code bleibt unfreigegeben.
- **Ein Token, das ein Administrator ausgestellt hat** (`POST /api/v1/token`), ist mit `urn:authagonal:admin-token` markiert und ausgenommen: Niemand hat sich angemeldet, was geprüft werden könnte.

Ein Code-Austausch wird nicht erneut geprüft, weil ein Code von einem Authorize ausgestellt wird, das gerade geprüft hat.

### Registrierungs-Domains {#registration-domains}

Eine OIDC- oder SAML-Verbindung auf Mandantenebene kann `registrationDomains` angeben, die E-Mail-Domains, deren Inhaber bei der Registrierung dorthin geleitet werden. So wird eine Vorgabe wie "alle Mitarbeitenden dieser Firma registrieren sich über ihre Microsoft-Verbindung" zur Konfiguration (`["acme.com", "acme.co.uk"]`). Sie gilt nur bei der Registrierung und nach den Organisationsregeln: Zuerst entscheidet die Regel einer Organisation, und eine Regel, die Passwort erlaubt, lässt die Adresse sich registrieren, was auch immer eine Verbindung angibt. Eine aufgeführte Domain erfasst ihre Subdomains, die längste Übereinstimmung gewinnt, und anders als `allowedDomains` lehnt sie nie eine Passwort-Anmeldung ab. Die Antwort ist das eigene `409 sso_required` des Logins mit einer `redirectUrl`, die die Adresse als `loginHint` trägt. Eine organisationseigene Verbindung kann keine tragen (`400 invalid_request`).

### Die Abfrage sign-in-methods {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` ist anonym und beantwortet, welche Methoden eine Adresse verwenden darf, damit die Login-App nur diese anzeigen kann, mit einem Hinweis, dass die Organisation die Anmeldung ihrer Mitglieder einschränkt. Sie liest nur die Domain der Adresse und sagt nie, ob ein Konto existiert. Siehe [Auth-API](auth-api#sign-in-methods).

Die Endpunkte sind auch hier dünn: `OrganizationSignInRulesOperations` hat `GetSignInRulesAsync`, `SetSignInRulesAsync` und `ClearSignInRulesAsync`, und `AddDomainAsync` nimmt ein optionales `verified` entgegen. `SignInRuleService` ist die eine Stelle, die jeder Zugang fragt: `FindAsync`, `EvaluateAsync` und `EvaluateRegistrationAsync` beurteilen, und `GetSignInMethodsAsync` beantwortet die Abfrage. Ein Host, der Organisationen auf einem anderen Weg schreibt, ruft `Invalidate()` auf oder wartet das Alter des Schnappschusses ab.

## Audit-Aktionen {#audit-actions}

Jeder Schreibvorgang läuft über `IAuditLogger`, mit dem Entitätstyp `organization` (`user` bei den letzten beiden) und dem Subject des aufrufenden Administrators als Akteur (die [erneute Prüfung](#re-checking-a-verified-domain) schreibt als `system:domain-recheck`).

| Aktion | Geschrieben, wenn | Detail |
|---|---|---|
| `organization.created` | eine Organisation angelegt wird | der Slug |
| `organization.updated` | eine Organisation aktualisiert wird | der Slug |
| `organization.deleted` | eine Organisation gelöscht wird | der Slug |
| `organization.member.added` | ein Mitglied hinzugefügt wird | `user=<userId>` |
| `organization.member.updated` | Status oder Rollen eines Mitglieds geändert werden | `user=<userId>` |
| `organization.member.removed` | ein Mitglied entfernt wird | `user=<userId>` |
| `organization.member.invited` | eine Einladung die `invited`-Mitgliedschaft anlegt | `user=<userId>` |
| `organization.member.joined` | eine `invited`-Mitgliedschaft bei der E-Mail-Bestätigung `active` wird (Akteur ist der Benutzer) | `user=<userId>` |
| `organization.domain_added` | eine Domain beansprucht wird | `domain=<domain>` |
| `organization.domain_verified` | eine Domain nachgewiesen wird | `domain=<domain>` |
| `organization.domain_missed` | der Eintrag einer verifizierten Domain erstmals fehlt | `domain=<domain>` |
| `organization.domain_lapsed` | eine Domain verfällt und niemanden mehr automatisch aufnimmt | `domain=<domain>` |
| `organization.domain_recovered` | die erneute Prüfung einen fehlenden Eintrag wiederfindet oder das Verifizieren einen Verfall aufhebt | `domain=<domain>` |
| `organization.domain_removed` | eine Domain freigegeben wird | `domain=<domain>` |
| `organization.sign_in_rules_set` | eine Anmelderegel wird gesetzt | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | eine Anmelderegel wird gelöscht | der Slug |
| `organization.backfill` | ein Backfill, der kein Probelauf ist | `organizationsCreated=<n> membershipsCreated=<n>` |
| `organization.scim_settings_set` | SCIM-Einstellungen werden gesetzt | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | SCIM-Einstellungen werden gelöscht | der Slug |
| `scim.organization_member_added` | ein SCIM-Verzeichnis ein Mitglied hinzufügt | `<userId>` |
| `scim.organization_member_linked` | ein SCIM-Verzeichnis ein Mitglied verknüpft | `<userId>` |
| `user.invited` | jemand eingeladen wird | die Adresse mit maskiertem lokalem Teil (`***@acme.com`) |
| `user.invite_resent` | eine Einladung erneut gesendet wird | dasselbe |

Die obigen Zeilen laufen über `AuditEntry` (`Authagonal.Core.Services`), das die Organisation, auf die sich eine Zeile bezieht, als eigenes Feld trägt: `OrganizationId`. Siehe [Audit-Zeilen nach Organisation](#audit-rows-by-organization). Die `scim.`-Zeilen haben den SCIM-Berechtigungsnachweis als Akteur, und [organisationsbezogenes SCIM](scim#audit-and-events) schreibt weitere davon.

### Audit-Zeilen nach Organisation {#audit-rows-by-organization}

`IAuditLogger` hat ein Default-Interface-Member, `LogAsync(AuditEntry entry, CancellationToken ct = default)`, das unverändert an das sechsparametrige `LogAsync(actor, action, entityType, entityId, detail, ct)` weiterleitet. `AuditEntry` ist `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`. Jede Zeile, die die Bibliothek über genau eine Organisation schreibt, läuft über das neue Member mit gesetzter `OrganizationId`: die `organization.*`-Aktionen oben (einschließlich `organization.member.invited` der Einladung und `organization.member.joined` der Aktivierung), die Zeile `scim.organization_member_added` und die übrigen Zeilen des [organisationsbezogenen SCIM](scim#audit-and-events) sowie die Zeilen zu SSO-Verbindungen und SCIM-Tokens (`saml_connection.created`, `saml_connection.updated`, `saml_connection.deleted`, `oidc_connection.created`, `oidc_connection.updated`, `oidc_connection.deleted`, `scim_token.created` und `scim_token.revoked`) einer an eine Organisation gebundenen Verbindung oder eines solchen Tokens; ist sie nicht gebunden, ist `OrganizationId` null. Zwei Zeilen tragen keine: `organization.backfill`, das viele Organisationen umfasst, sowie `user.invited`, das den Benutzer betrifft (die Zeile der Organisation wird im selben Aufruf geschrieben). `user.invite_resent` trägt die Id der Organisation, für die die ausstehende Einladung gilt, und keine, wenn keine einzelne Organisation aussteht.

Ein Logger, der das Member überschreibt, kann Zeilen nach Organisation speichern und lesen; einer, der nur die sechsparametrige Methode implementiert, erhält jede Zeile genau wie zuvor, ein Host, der nichts ändert, sieht also keine Änderung. Die Bibliothek speichert selbst keine Audit-Zeilen, das Lesen nach Organisation ist daher Sache des Loggers des Hosts. Für das, was die Bibliothek selbst speichert, siehe [Die Ereignisse einer Organisation lesen](#reading-an-organizations-events).

## Organisationsereignisse {#organization-events}

Ein Host, der etwas Eigenes mit den Organisationen im Gleichlauf halten muss (Lizenzplätze, Abrechnung, einen Cache der Berechtigungen), kann sich von der Bibliothek über jede Änderung informieren lassen. Jede Änderung an einer Organisation, einer ihrer Mitgliedschaften oder einer ihrer Domains wird im eigenen Speicher des Hosts aufgezeichnet und dann an eine Senke (Sink) übergeben, die der Host registriert, gleichgültig, was die Änderung ausgelöst hat: die Admin-API, eine Einladung und ihre Aktivierung, die automatische Mitgliedschaft, eine organisationsbezogene Anmeldung, SCIM, das Bereinigen eines gelöschten Kontos oder ein Aufruf des Hosts an `OrganizationOperations` oder an die Stores. Eine erneute Prüfung, die nur festhält, wann eine Domain zuletzt gefunden oder vermisst wurde, löst kein Ereignis aus; ein Verfall und seine Aufhebung sind `organization.updated`.

**Ereignisse sind aus, bis ein Host sie aktiviert.** Ohne den folgenden Aufruf wird nichts aufgezeichnet, dekoriert oder zugestellt, es wird keine Tabelle angelegt, und Organisationen verhalten sich wie immer.

### Ereignisse aktivieren {#turning-events-on}

Implementieren Sie `IOrganizationEventSink` (`Authagonal.Core.Services`) und registrieren Sie es mit `AddAuthagonalOrganizationEvents<TSink>`:

```csharp
public sealed class SeatSink(ISeatLedger seats) : IOrganizationEventSink
{
    public Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
        => seats.ApplyAsync(evt, ct);   // throw to have the event offered again
}

builder.Services.AddAuthagonal(builder.Configuration);
builder.Services.AddAuthagonalOrganizationEvents<SeatSink>(o =>
{
    o.RetryMaxDelay = TimeSpan.FromMinutes(1);
});
```

**Die Reihenfolge des Aufrufs ist wichtig.** Rufen Sie ihn nach `AddAuthagonal` (oder `AddAuthagonalCore`) und nach der Registrierung des Storage-Providers auf. Er dekoriert die zu diesem Zeitpunkt registrierten `IOrganizationStore` und `IOrganizationMembershipStore` (jeweils die letzte Registrierung, gleich welcher Lebensdauer); ein Store, der nach dem Aufruf registriert wird, wird nicht erfasst. Ist einer der beiden Stores nicht registriert, wirft er eine `InvalidOperationException`, die diese Reihenfolge nennt, und er wirft auch, wenn er zweimal aufgerufen wird. Er registriert die Senke als Scoped (ein neuer Scope pro Zustellungsdurchlauf), die konfigurierten `OrganizationEventOptions` als Singleton (an seiner Anwesenheit erkennen die Ereignisroute und die übrigen Komponenten, dass Ereignisse aktiv sind), den Dispatcher als Hosted Service und einen In-Memory-`IOrganizationEventStore` nur dann, wenn der Storage-Provider keinen registriert hat; der In-Memory-Store verliert seine Ereignisse mit dem Prozess, verwenden Sie also einen Provider, der sie behält (siehe [Wo Ereignisse gespeichert werden](#where-events-are-stored)).

**Ihre Organisations-Stores müssen auch außerhalb einer Anfrage funktionieren.** Ereignisse sind für Hosts gedacht, deren Organisations-Stores außerhalb einer Anfrage dieselben Daten liefern. Der Dispatcher löst die Stores in einem Hintergrund-Scope ohne Anfrage auf; Stores, die ihren Mandanten aus der aktuellen Anfrage ableiten, würden Einträge daher gegen den falschen oder gar keinen Mandanten auflösen.

`OrganizationEventOptions` hat fünf Einstellungen, alle vom Typ `TimeSpan` und alle positiv, wobei `RetryMaxDelay` nicht kürzer als `RetryInitialDelay` sein darf:

| Einstellung | Standard | Bedeutung |
|---|---|---|
| `PendingTimeout` | 30 Sekunden | Wie alt ein angekündigter, aber nie festgeschriebener Schreibvorgang sein muss, bevor der Dispatcher ihn anhand des aktuellen Zustands im Store auflöst |
| `PollInterval` | 2 Sekunden | Wie oft der Dispatcher nach Arbeit sucht |
| `RetryInitialDelay` | 1 Sekunde | Die Wartezeit, bevor ein Ereignis, bei dem die Senke geworfen hat, erneut angeboten wird; jeder weitere Fehlschlag desselben Ereignisses verdoppelt sie |
| `RetryMaxDelay` | 5 Minuten | Die längste Wartezeit zwischen Versuchen für ein Ereignis |
| `Retention` | 30 Tage | Wie lange ein zugestelltes Ereignis aufbewahrt wird, gerechnet ab seinem `OccurredAt`, bevor es bereinigt wird; mindestens 1 Stunde |

`PollInterval` darf höchstens 1 Tag betragen, die anderen vier höchstens 36500 Tage; die Registrierung lehnt einen längeren Wert ab, ebenso eine `Retention` unter 1 Stunde.

### Das Ereignis {#the-event}

`OrganizationEvent` (`Authagonal.Core.Models`) trägt:

| Eigenschaft | Bedeutung |
|---|---|
| `Id` | Eindeutig und bei jeder erneuten Zustellung desselben Ereignisses gleich |
| `Type` | Einer der zehn Typen unten (die Konstanten von `OrganizationEventTypes`) |
| `OrganizationId` | Die Organisation, zu der die Änderung gehört. Immer gesetzt |
| `Version` | Die Version des Subjekts nach der Änderung: je Subjekt streng aufsteigend, Lücken sind erlaubt. Eine [Wiederherstellung](backup-restore) setzt sie zurück |
| `OccurredAt` | Wann der Zustand, den das Ereignis trägt, nach dem Schreibvorgang aus dem Store zurückgelesen wurde |
| `Organization` | Die Felder der Organisation, bei `organization.*`- und `organization.domain.*`-Ereignissen |
| `Membership` | `UserId`, `Status`, `Roles` und `GroupRoles`, bei `organization.member.*`-Ereignissen. `EffectiveRoles()` liefert die Rollen, die zählen |
| `Domain` | `Domain` und `VerifiedAt`, bei `organization.domain.*`-Ereignissen |

Ein **Subjekt** ist eine Organisation (über ihre ID) oder eine Mitgliedschaft (über Organisations-ID und Benutzer-ID). Versionen zählen je Subjekt: Die Ereignisse der Organisation teilen sich einen Zähler, die jedes Mitglieds je einen eigenen.

| `Type` | Ausgelöst, wenn | Trägt |
|---|---|---|
| `organization.created` | eine Organisation angelegt wird | `Organization` nach der Änderung |
| `organization.updated` | ein Feld der Organisation sich ändert, eine Domain hinzukommt oder sich Felder einer Domain ändern (auch eine aufgehobene oder neu gestempelte `VerifiedAt`) | `Organization` nach der Änderung |
| `organization.deleted` | eine Organisation gelöscht wird | `Organization` wie sie war |
| `organization.member.invited` | eine Mitgliedschaft `invited` wird (aus nicht vorhanden, `active` oder `suspended`) | `Membership` nach der Änderung |
| `organization.member.joined` | eine Mitgliedschaft `active` wird (aus nicht vorhanden, `invited` oder `suspended`) | `Membership` nach der Änderung |
| `organization.member.suspended` | eine Mitgliedschaft `suspended` wird | `Membership` nach der Änderung |
| `organization.member.removed` | eine Mitgliedschaft gelöscht wird oder ein Verzeichnis sie als `removed` markiert | `Membership` wie sie vor dem Entfernen war |
| `organization.member.roles_changed` | sich die Menge der Rollen ändert, die zählen (`EffectiveRoles()`), und der Status nicht | `Membership` nach der Änderung |
| `organization.domain.verified` | `VerifiedAt` einer Domain von null auf einen Wert wechselt oder eine Domain bereits verifiziert hinzukommt (dann wird auch `organization.updated` ausgelöst) | `Organization` nach der Änderung und `Domain` als verifiziert |
| `organization.domain.removed` | eine Domain aus der Organisation entfernt wird | `Organization` nach der Änderung und `Domain` wie sie war (einen Zustand danach gibt es nicht) |

Das sind die Ereignistypen. Es sind nicht die Audit-Aktionen: `organization.domain_verified` ist die Audit-Zeile, die eine Domain-Verifizierung schreibt, `organization.domain.verified` ist das Ereignis.

Welcher Typ bei einer Änderung ausgelöst wird, ergibt sich aus dem Zustand vor und nach einem Schreibvorgang im Store. Eine Statusänderung, die zugleich Rollen ändert, löst allein das Statusereignis aus, das die neuen Rollen trägt. Ein Schreibvorgang, der nichts ändert, löst nichts aus. Ausnahme: Schreibt eine andere Instanz dieselbe Organisation oder Mitgliedschaft, während ein Schreibvorgang läuft, löst dieser ein Ereignis mit dem gespeicherten Zustand aus, auch wenn er selbst nichts geändert hat, damit das Ereignis der anderen Instanz nicht das letzte Wort behält. Ein Schreibvorgang auf eine Organisation kann `organization.updated` zusammen mit Domain-Ereignissen auslösen; ein Schreibvorgang, dessen einzige Änderungen Domain-Verifizierungen oder -Entfernungen (und `UpdatedAt`) sind, löst allein diese Domain-Ereignisse aus; ein Schreibvorgang, der nur `UpdatedAt` ändert, löst nichts aus. Domains werden über den Namen zugeordnet, und `CreatedAt` und `UpdatedAt` sind Buchführung, die der Vergleich ignoriert.

### Zustellungsgarantien {#delivery-guarantees}

- **Vor der Zustellung aufgezeichnet.** Das Ereignis wird in den Ereignis-Store geschrieben, bevor die Senke davon erfährt, und erst weitergereicht, wenn die Änderung selbst gespeichert ist. Ein Schreibvorgang, der fehlschlägt oder bei dem der Prozess auf halbem Weg stirbt, erzeugt kein Ereignis, es sei denn, der gespeicherte Zustand hat sich tatsächlich geändert: Nach `PendingTimeout` vergleicht der Dispatcher den aktuellen Zustand der Organisation oder Mitgliedschaft mit dem Zustand vor dem Schreibvorgang und zeichnet ein Ereignis auf, wenn sie sich unterscheiden.
- **Mindestens einmal.** Ein Ereignis gilt erst als zugestellt, wenn `DeliverAsync` zurückkehrt. Eine Senke, die wirft, erhält dasselbe Ereignis nach einer Wartezeit erneut (`RetryInitialDelay`, sich bis `RetryMaxDelay` verdoppelnd), und spätere Ereignisse warten dahinter. Keines wird übersprungen, also geht keines verloren; der Store bewahrt ein zugestelltes Ereignis für `Retention` auf.
- **In Festschreibungsreihenfolge.** Ereignisse werden einzeln in der Reihenfolge zugestellt, in der sie im Store festgeschrieben wurden, von einem einzigen Dispatcher. Ist Clustering konfiguriert, stellt nur der Leader zu. Ohne Clustering stellt jede Instanz zu, was ein Ereignis doppelt zustellen, aber nie eines verlieren kann.
- **Möglicherweise doppelt zugestellt.** Ein Absturz, nachdem die Senke ein Ereignis angenommen hat und bevor es als zugestellt markiert wurde, ein Failover oder eine zweite Instanz stellt es erneut zu, mit derselben `Id`.

Schreibvorgänge nebenläufiger Schreiber auf ein Subjekt erhalten aufsteigende Versionen, und die höchste Version trägt den neuesten gespeicherten Zustand, gleich welches Ereignis einen Konsumenten zuerst erreicht.

### Ereignisse in einem Konsumenten anwenden {#applying-events-in-a-consumer}

Behandeln Sie `DeliverAsync` als idempotent. Überspringen Sie ein Ereignis, dessen `Id` Sie schon angewendet haben, und behalten Sie je Subjekt den Zustand der höchsten angewendeten `Version`; ein Ereignis mit niedrigerer oder gleicher Version für dasselbe Subjekt ist älterer Zustand und ändert nichts. So bleibt der Konsument beim neuesten Zustand, ob ein Ereignis doppelt oder in falscher Reihenfolge eintrifft. Versionen können Nummern überspringen und steigen nur, bis eine Sicherung wiederhergestellt wird; warten Sie also nie auf eine fehlende.

**Eine Wiederherstellung setzt die Versionen zurück.** Das Wiederherstellen einer Sicherung bringt die Versionen zusammen mit den übrigen Daten auf den Stand zum Zeitpunkt der Sicherung zurück. Spätere Änderungen werden von dort aus nummeriert und können gleich oder niedriger sein als die höchste Version, die Sie kennen. Verwerfen Sie nach einer Wiederherstellung Ihre gemerkten Versionsstände und lesen Sie den aktuellen Zustand der Organisationen und Mitglieder neu ein, bevor Sie weitere Ereignisse anwenden.

```csharp
public async Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
{
    var subject = evt.Membership is { } m ? $"{evt.OrganizationId}/{m.UserId}" : evt.OrganizationId;
    if (!await ledger.TryAdvanceAsync(subject, evt.Version, ct)) return;   // already applied, or older

    switch (evt.Type)
    {
        case OrganizationEventTypes.MemberRemoved:
            await seats.ReleaseAsync(evt.OrganizationId, evt.Membership!.UserId, ct); break;
        case OrganizationEventTypes.MemberJoined:
        case OrganizationEventTypes.MemberRolesChanged:
            await seats.SetRolesAsync(evt.OrganizationId, evt.Membership!.UserId, evt.Membership.EffectiveRoles(), ct); break;
        // ...
    }
}
```

`TryAdvanceAsync` ist hier die eigene Methode des Hosts: ein atomares Compare-and-Set der höchsten angewendeten Version des Subjekts. Ein Entfernen oder Löschen trägt den Zustand, wie er war; wenden Sie es als Löschung an und merken Sie sich seine Version, damit ein später eintreffendes älteres Ereignis des Subjekts es nicht zurückbringt.

### Wo Ereignisse gespeichert werden {#where-events-are-stored}

Jeder Provider bewahrt Ereignisse in seinem eigenen Store auf und implementiert dazu `IOrganizationEventStore` (`Authagonal.Core.Stores`): Azure Table Storage in `Authagonal.AzureProvider`, DynamoDB in `Authagonal.AwsProvider` sowie Postgres und SQLite in `Authagonal.SqlProvider`. Der Store hält die ausstehenden Einträge, einen Versionszähler je Subjekt, die festgeschriebenen Ereignisse mit ihren Zustellmarkierungen und eine storeweite Festschreibungsfolge. Der Versionszähler wird durch einen einzigen atomaren Schreibvorgang erhöht (ein ETag-geprüftes Update bei Azure, ein `UpdateItem` mit `ADD` bei DynamoDB, eine einzelne `UPDATE`-Anweisung bei SQL), und das Festschreiben eines Ereignisses ist über seine `Id` idempotent.

**Seine Tabellen werden erst angelegt, wenn Ereignisse aktiviert werden.** Jeder Provider registriert seinen Ereignis-Store neben seinen Organisations-Stores, legt die Tabellen des Stores aber erst bei der ersten Verwendung an, die nur die Dekoratoren und der Dispatcher auslösen. Ein Host, der `AddAuthagonalOrganizationEvents` nie aufruft, erhält keine neue Tabelle, keinen Dekorator und keinen Hosted Service. Ein Host mit einem eigenen Store implementiert das Interface und registriert es vor dem Aufruf als Singleton.

### Die Ereignisse einer Organisation lesen {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` beantwortet die aufgezeichneten Ereignisse einer Organisation, neueste zuerst (die Umkehrung der Reihenfolge, in der sie festgeschrieben wurden, nie nach `OccurredAt` oder `Version` geordnet), als `{ "items": [...], "nextCursor": "..." }`, paginiert wie [Mitglieder auflisten](admin-api#list-members) und mit derselben Admin-Autorisierung. Sie antwortet mit `404`, wenn Ereignisse nicht aktiviert sind. Siehe [Admin-API](admin-api#list-organization-events). Das `404` bei nicht aktivierten Ereignissen trägt den Fehler `organization_events_not_enabled`. Die Ereignisse einer gelöschten Organisation bleiben lesbar, neueste zuerst, bis sie bereinigt werden; `organization_not_found` wird nur für eine Id ohne Organisation, ohne Cursor und ohne Ereignisse geliefert.

## Organisationsbezogene Rollen {#organization-scoped-roles}

`OrganizationMembership.Roles` enthält die Rollen, die ein Benutzer **innerhalb** dieser Organisation hat. Die Namen stammen aus dem bestehenden Rollenkatalog des Mandanten: Ein ISV deklariert „Auditor“ einmal, und jeder Kunde vergibt die Rolle an seine eigenen Leute.

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` enthält die Rollen, die die [SCIM-Gruppen](scim#groups) der Organisation geben. Sie wird getrennt geführt, sodass das Speichern von `Roles` die Rolle einer Gruppe nie dauerhaft macht. `EffectiveRoles()` ist beides zusammen und ist das, was überall zählt, wo dieser Abschnitt von Rollen spricht.

Sie werden im Claim `roles` mit den dem Benutzer direkt zugewiesenen Rollen und den über eine SCIM-Gruppenmitgliedschaft gewährten Rollen vereinigt, unter derselben Prüfung des Scopes `roles`. Ein Resource Server muss nicht wissen, ob eine Rolle mandantenweit oder pro Organisation gewährt wurde, er **muss** aber `org_id` zusammen mit `roles` lesen, denn derselbe Rollenname bedeutet jetzt „in dieser Organisation“.

Vier Regeln begrenzen das:

- **Nur eine explizit ausgewählte Organisation steuert Rollen bei**: eine, die über den Parameter `organization` oder eine Client-Beschränkung mit einem einzigen Eintrag benannt wird. Eine über `AuthUser.OrganizationId` geerbte Organisation steuert keine bei, dieselbe Asymmetrie wie bei der Mitgliedschaftsprüfung.
- **Nur eine `active`-Mitgliedschaft steuert Rollen bei.** Ein eingeladenes, aber nicht angenommenes oder ein gesperrtes Mitglied gewährt nichts, genau wie es nichts autorisiert.
- **Rollen überschreiten nie Organisationsgrenzen.** Sie werden aus der Mitgliedschaftszeile gelesen, die über die ausgewählte Organisation adressiert ist; eine in einer Organisation gehaltene Rolle kann also kein Token erreichen, das für eine andere ausgestellt wird.
- **Reservierte Präfixe werden entfernt.** Eine Rolle, die mit `tenant:` oder `platform:` beginnt, wird bei der Vereinigung verworfen und auf Stufe Warning protokolliert. Eine Mitgliedschaftszeile sind kundenbezogene Daten; eine Mitgliedschaft, die `tenant:admin` gewähren könnte, würde aus „darf meine eigene Organisation verwalten“ ein „darf den Mandanten administrieren“ machen. Direkt zugewiesene Rollen und die mandantenweiten SCIM-Zuordnungen von Gruppen zu Rollen, die nie die Gruppen einer Organisation lesen, sind nicht betroffen: Diese schreibt ein Betreiber über eine authentifizierte Admin-Oberfläche, und das ist die Befugnis, die eine Mitgliedschaftszeile nicht hat.

Rollen werden bei jeder Refresh-Rotation erneut aus der Mitgliedschaftszeile gelesen; eine Änderung erreicht eine laufende Sitzung also beim nächsten Refresh.

Mandantenweite Rollen werden mit denen der Organisation **vereinigt**, nicht durch sie ersetzt: `tenant:admin` ist Portal-Befugnis und bleibt erhalten, wenn eine Organisation ausgewählt wird.

### Member, Administrator und AccountOwner {#member-administrator-and-accountowner}

Eine Anwendung, deren Organisationen gewöhnliche Mitglieder, Administratoren und einen Eigentümer haben, hält diese Rollen hier, ohne ein eigenes Rollenmodell: Die Rollennamen `Member`, `Administrator` und `AccountOwner` werden wie jede andere organisationsbezogene Rolle in `OrganizationMembership.Roles` geschrieben und gelangen unter den vier obigen Regeln in den Claim `roles` eines Mitglieds, das sich für diese Organisation anmeldet.

```csharp
membership.Roles = ["AccountOwner"];
```

Die Bibliothek gibt den drei Namen keine eigene Bedeutung: Sie prüft sie nicht, ordnet sie nicht in eine Rangfolge und lässt keine eine andere einschließen; ein Mitglied, das `Administrator` und `AccountOwner` halten soll, hat daher beide in der Liste. Was jede erlaubt, entscheidet der Resource Server. Eine Änderung der Rollen eines Mitglieds über die [Admin-API](admin-api#update-member) (oder einen anderen Schreiber) löst `organization.member.roles_changed` aus, sobald [Ereignisse](#organization-events) aktiviert sind.

### Rollengebundene Scopes bei der Autorisierung {#role-gated-scopes-at-authorize}

Ein Scope mit `Scope.AllowedRoles` wird nur einem Benutzer gewährt, der eine dieser Rollen hält. An `/connect/authorize` wird die Prüfung gegen die Rollen angewendet, die das Token des Codes im Claim `roles` tragen wird: die eigenen Rollen des Kontos und, nur wenn eine Organisation **explizit ausgewählt** ist (der Parameter `organization`, eine organisationsbezogene SSO-Verbindung oder ein Client, der auf genau eine Organisation beschränkt ist; siehe [Rangfolge](#precedence)), die Rollen, die eine SCIM-Gruppenzuordnung gewährt, sowie die Rollen der `active`-Mitgliedschaft in ihr. Ist keine Organisation ausgewählt, sieht die Prüfung nur die eigenen Rollen des Kontos. Ein an `Administrator` oder `AccountOwner` gebundener Scope wird bei der Autorisierung daher einem Mitglied gewährt, das die Rolle in der ausgewählten Organisation hält, wie es beim Refresh schon der Fall ist. Es gelten dieselben vier Regeln: Eine über `AuthUser.OrganizationId` geerbte Organisation steuert keine Rollen bei, ein eingeladenes oder gesperrtes Mitglied steuert keine bei, eine deaktivierte Organisation oder eine, die der Client nicht nutzen darf, steuert keine bei, und eine Rolle mit reserviertem Präfix wird entfernt. Die zweite Regel hat eine Ausnahme: Eine fehlende oder `invited`-Mitgliedschaft eines Benutzers, den die [automatische Mitgliedschaft](#verified-domains-and-automatic-membership) bei der Subjektauflösung aufnehmen wird, zählt die Rollen, die die beigetretene Zeile tragen wird (keine bei fehlender Zeile, die angebotenen Rollen bei einer eingeladenen), im Speicher berechnet und nie geschrieben, sodass Gate und Token nicht voneinander abweichen können.

Die Abfrage liest nur. Sie läuft nur, wenn die eigenen Rollen des Kontos bereits einen angeforderten Scope kosten; ein Host, dessen Scopes keine Organisationsrolle nennen, liest also nichts zusätzlich und sieht keinen Unterschied. Sie schreibt, lehnt ab und wirft nie: Die automatische Mitgliedschaft und jede Ablehnung bleiben dort, wo sie waren, bei der Auflösung des Subjekts. Ein Scope, auf den der Benutzer weiterhin keinen Anspruch hat, wird verworfen, oder die Anfrage wird mit `access_denied` abgelehnt, wenn kein angeforderter Scope übrig bleibt. Der [Device Flow](#device-flow) kennt weder den Parameter `organization` noch eine SSO-Verbindung, aber ein auf genau eine Organisation beschränkter Device-Client wählt diese aus (siehe [Vorrang](#precedence)); an beiden Device-Prüfungen (Freigabe-Bildschirm und Freigabe selbst) kommen daher zu den Rollen des Freigebenden wie bei der Autorisierung die Rollen hinzu, die eine SCIM-Gruppenzuordnung gewährt, sowie die Rollen seiner `active`-Mitgliedschaft in dieser Organisation. Ein Device-Client ohne Beschränkung oder mit mehreren Organisationen wählt keine aus, und seine Prüfungen sehen nur die eigenen Rollen des Kontos.

## Eine Organisation in einer Autorisierungsanfrage auswählen {#selecting-an-organization-on-an-authorization-request}

Senden Sie `organization` mit dem Slug oder der ID einer Organisation:

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

Der Wert muss `^[A-Za-z0-9._~-]{1,200}$` entsprechen (der Zeichensatz „unreserved“ aus RFC 3986); alles andere ergibt `invalid_request`. Wie er aufgelöst wird, hängt von der Groß- und Kleinschreibung ab:

- **Irgendein Großbuchstabe → nur als ID aufgelöst, exakt.** Slugs bestehen nur aus Kleinbuchstaben, ein solcher Wert kann also keiner sein. Ihn in Kleinbuchstaben umzuwandeln und trotzdem den Slug-Index zu befragen, hieße zu fragen, ob der Slug irgendeiner Organisation die kleingeschriebene Form dieser ID ist; träfe das zu, bekäme ein Aufrufer, der eine ID nennt, einen anderen Kunden.
- **Nur Kleinbuchstaben → zuerst als Slug, dann als ID.** Der Wert könnte beides sein, und eine Relying Party sendet in der Regel einen Slug. Das ist eindeutig, weil ein Store nicht zulässt, dass sich eine ID und ein Slug einen Wert teilen.

`org_slug` und `org_id` werden als Aliasse akzeptiert: Beide sind bei anderen Anbietern verbreitet, und den nicht gewählten stillschweigend zu ignorieren, wäre schlimmer, als beide zu akzeptieren. Werden zwei gesendet, die *verschiedene* Organisationen bezeichnen, wird die Anfrage mit `invalid_request` abgelehnt: Die Anfrage bedeutet zwei Dinge, und welche der Server auch wählte, der Relying Party wäre die andere mitgeteilt worden. Die Wiederholung eines der drei wird aus demselben Grund abgelehnt wie bei `redirect_uri`.

Der Parameter übersteht den Umweg über die Login-UI, weil die gesamte Autorisierungs-URL als `returnUrl` mitreist. Er funktioniert auch ohne zusätzlichen Aufwand mit [Pushed Authorization Requests](par): Der PAR-Endpunkt speichert jedes Feld, das er erhält, und `/connect/authorize` liest statt der Query die übertragene Nutzlast.

### Rangfolge {#precedence}

Die Organisation wird in dieser Reihenfolge aufgelöst:

1. **Bei einem Refresh die Organisation, für die der Grant ausgestellt wurde.**
2. **Die Organisation, für die eine [organisationsbezogene SSO-Verbindung](self-service-sso#organisation-scoped-connections) diese Sitzung authentifiziert hat.** Die einzige Quelle hier, die *nachgewiesen* statt von einem Aufrufer behauptet wurde: Der Benutzer hat sich bei einem IdP angemeldet, der zu genau einer Organisation gehört. Eine Anfrage, die eine andere nennt, wird mit `access_denied` abgelehnt, statt stillschweigend für die andere ausgestellt zu werden.
3. **Der Parameter `organization`.**
4. **`OAuthClient.RestrictedToOrganizationIds`, wenn es genau einen Eintrag enthält.** Eine Anwendung pro Kunde benennt ihre Organisation einmal, bei der Registrierung, und ihre Relying Party sendet überhaupt keinen Parameter. Das ist die Form, die die meisten Produkte mit einer Instanz pro Kunde wollen.
5. **`AuthUser.OrganizationId`**: die eigene gespeicherte Organisation des Kontos.

Die Regeln 1-4 sind *explizite* Auswahlen und müssen die Mitgliedschaftsprüfung bestehen. Regel 5 verlangt keine Mitgliedschaft: Der Kontodatensatz ist selbst die Behauptung der Zugehörigkeit, und eine zweite zu verlangen, würde jeden bestehenden Benutzer aussperren, sobald die passende Organisation angelegt wird. Eine Mitgliedschaft mit dem Status `suspended` oder `removed` hat Vorrang vor dem Datensatz; eine mit `invited` nicht, sodass eine `OrganizationId` am Konto, die kein Entfernen geleert hat, auch für jemanden weiter gilt, der zugleich eingeladen ist. Ein Mitglied mit dem Status `suspended` oder `removed` erbt nichts aus `AuthUser.OrganizationId` (das Token trägt kein `org_id`), und das Entfernen einer Mitgliedschaft, über die Admin-API oder `OrganizationOperations`, leert auch die `OrganizationId` des Kontos, wenn sie diese Organisation nennt, da sich eine gelöschte Zeile nicht von einer unterscheiden lässt, die es nie gab. Ein Host, der Mitgliedschaftszeilen direkt über `IOrganizationMembershipStore` löscht, muss das Feld selbst leeren.

Beim Entfernen eines Mitglieds wird am Konto vermerkt, was dabei weggenommen wurde. Die `OrganizationId` wird wiederhergestellt, sobald die Mitgliedschaft der Person wieder `active` ist (über die Mitglieder-API oder das Verzeichnis der Organisation hinzugefügt, dort aktiviert, über eine verifizierte Domain oder eine Anmeldung über die eigene Verbindung der Organisation beigetreten oder durch Annahme einer Einladung), sofern dem Konto inzwischen keine andere gegeben wurde. Wird sie als `invited` oder `suspended` wieder hinzugefügt, bleibt das Feld bis dahin leer und der Vermerk erhalten. Eine Sperre gilt nur für die Organisation, in der sie besteht: Bezeichnet ein Altwert zwei Organisationen, so trägt das Konto ihn bei einer aktiven Mitgliedschaft in einer davon weiterhin, und das Entfernen der Person aus der anderen lässt ihn stehen. Laufen das Hinzufügen und das Entfernen einer Person gleichzeitig, folgt das Feld der Mitgliedschaft, die übrig bleibt: Ohne eine solche behält das Konto die Organisation nicht. Ein Altwert, der zwei Organisationen bezeichnete und durch das Entfernen aus beiden weggenommen wurde, wird beim Wiederhinzufügen zu einer von beiden wiederhergestellt.

Die Vermerke sind benutzerdefinierte Attribute des Kontos. Es behält sie für die 20 Organisationen, aus denen die Person zuletzt entfernt wurde. Bei einer älteren stellt das erneute Hinzufügen nichts wieder her, und das Anlegen durch ihr Verzeichnis ist `409`. Dasselbe gilt, wenn die benutzerdefinierten Attribute des Kontos keinen Platz für einen Vermerk lassen (mehr als 32.500 Zeichen als gespeichertes JSON, wobei Nicht-ASCII-Zeichen als die sechs Zeichen langen Escape-Folgen zählen, als die sie geschrieben werden; auf Azure Table mit Feldverschlüsselung mehr als 24.000): Die Entfernung läuft ohne ihn weiter, eine Warnung wird protokolliert, `OrganizationId` wird trotzdem geleert, und erneutes Hinzufügen stellt es nicht wieder her. Wo der Wert, den das Entfernen weggenommen hat, die Organisation nicht mehr bezeichnet, etwa wenn eine über ihren Anzeigenamen einem Altwert zugeordnete seither umbenannt wurde, erhält das Konto stattdessen die ID der Organisation.

Eine [Provisionierungs](provisioning)-App, die eine Organisation zurückgibt, weist sie zu. Ein Konto ohne `OrganizationId` übernimmt die, die eine App zurückgibt, und eine App, die den Benutzer noch nicht provisioniert hat, wird auch später noch gefragt, zum Beispiel wenn ein Client, der sie erfordert, erstmals autorisiert wird. Eine App, die für ein entferntes Mitglied weiterhin die Organisation zurückgibt, setzt die Kennzeichnung also wieder: Entfernen Sie das Mitglied auch dort.

Bevor sich jemand authentifiziert hat (Home-Realm-Discovery, die Provider-Liste der Anmeldeseite, `/sso-check`), gibt es weder Benutzer noch Grant; daher werden die Regeln 3, 4 und anschließend `ITenantContext.OrganizationId` für sich allein aufgelöst. Siehe [Organisationsbezogene Verbindungen](self-service-sso#organisation-scoped-connections).

## Einen Client auf eine Organisation beschränken {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

Jeder Eintrag muss der Form einer Organisations-ID `^[A-Za-z0-9._~-]{1,200}$` entsprechen; die Admin-API antwortet auf einen leeren oder fehlerhaften Eintrag mit `400 invalid_request`, denn eine Beschränkung, die eine ID auflistet, die kein `organization`-Parameter senden kann, passt auf nichts, und eine Beschränkung, die auf nichts passt, lehnt jede Anfrage ab. Eine `null`-Liste wird zu einer leeren normalisiert.

Leer (was jeder bestehende Client hat) bedeutet uneingeschränkt. Eine Anfrage, deren Organisation nicht auf der Liste steht, wird mit `access_denied` abgelehnt. Eine Liste mit einem Eintrag wählt zusätzlich aus, gemäß Regel 4 oben. Eine Liste mit mehreren Einträgen beschränkt, wählt aber nicht aus: Die Anfrage muss dennoch eine benennen, sonst wird sie mit `account_selection_required` abgelehnt.

## Organisationen auf der Anmeldeseite {#organizations-on-the-login-page}

Bevor sich jemand angemeldet hat, gibt es keinen Benutzer; die Anmeldeseite muss daher aus dem Request selbst erfahren, für welche Organisation sie gilt. `PreAuthOrganizationResolver` tut das für die Anmeldeseite in der folgenden Reihenfolge; die erste Regel, die eine Organisation nennt, gewinnt.

1. **Eine maßgebliche Host-Zuordnung.** Der Host hat die Domain des Requests an eine Organisation gebunden und die Zuordnung als maßgeblich gekennzeichnet (siehe [Einen Host an eine Organisation binden](#pinning-a-host-to-an-organization)). Eine Zuordnung, die keine existierende Organisation nennt (eine gelöschte), gilt als keine Zuordnung: Die Auflösung läuft weiter. Die Anmeldeseite tut das stillschweigend; nur die Durchsetzung auf `/connect/authorize` und `/connect/par` protokolliert eine Warnung.
2. **`organization` nur auf `/accept-invite`.**
3. **Die Organisation der Autorisierungsanfrage**: `organization`, `org_slug` oder `org_id` in der Query von `returnUrl` oder innerhalb der gepushten Anfrage, die ihr `request_uri` benennt; deren Parameter und Client ersetzen dann die äußeren.
4. **Der einzelne Eintrag in `RestrictedToOrganizationIds` eines aktivierten Clients.**
5. **Eine nicht maßgebliche Zuordnung**, zuletzt.

Jeder Name wird zuerst als Slug und dann als Id aufgelöst, wie unter [Eine Organisation in einer Autorisierungsanfrage auswählen](#selecting-an-organization-on-an-authorization-request). Diese Auflösung prüft nicht, ob die Organisation aktiviert ist; die Anmeldeseite einer deaktivierten Organisation zeigt also weiterhin ihr Branding, während der Autorisierungsendpunkt sie weiterhin ablehnt. Jeder Fehler führt zu „keine Organisation“, nie zu einer Fehlerseite.

### Einen Host an eine Organisation binden {#pinning-a-host-to-an-organization}

Ein Host kennzeichnet die für einen Request aufgelöste Organisation als maßgeblich, indem er aus `ITenantContext.OrganizationIdIsAuthoritative` (ein Default-Interface-Member, standardmäßig `false`) `true` zurückgibt. Eine Zuordnung ist nur maßgeblich, wenn dieser Wert `true` und `OrganizationId` nicht leer ist. Ein Host, der keines von beidem setzt, verhält sich wie bisher: Die Zuordnung steht an letzter Stelle (Regel 5 oben).

Der eigenständige Server braucht keinen Code. Ordnen Sie unter `Organizations:PinnedHosts` jedem Hostnamen eine Organisations-**Id** (keinen Slug) zu:

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

oder ohne Datei:

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

Der Host wird ohne Beachtung der Groß-/Kleinschreibung mit dem Hostnamen des Requests verglichen; der Port wird ignoriert. Ein passender Eintrag setzt `OrganizationId` und macht sie maßgeblich; ohne Eintrag oder ohne Abschnitt ändert sich nichts. Eine Id, die keine Organisation benennt, ist eine hängende Zuordnung und wird wie oben behandelt.

### Was eine maßgebliche Zuordnung durchsetzt {#what-an-authoritative-pin-enforces}

Unter einer maßgeblichen Zuordnung sind `/connect/authorize` und `POST /connect/par` (und kein anderer Endpunkt) an die zugeordnete Organisation gebunden:

- Bei einem Request, der keine Organisation nennt (`organization`, `org_slug` oder `org_id`), wird `organization=<zugeordnete Id>` ergänzt: in der Query, bei PAR im Formularkörper. Bei einer Autorisierungsanfrage mit `request_uri` wird die Zuordnung auf die Parameter der gespeicherten Anfrage angewendet, die sie benennt: Nennt diese keine Organisation, wird sie mit der zugeordneten fortgesetzt; nennt sie eine andere, wird sie wie unten abgelehnt. Diese Parameternamen werden ohne Beachtung der Groß- und Kleinschreibung verglichen.
- Ein Request, der die zugeordnete Organisation nennt (per Slug oder Id), wird durchgelassen.
- Ein Request, der eine andere oder eine nicht existierende Organisation nennt, wird abgelehnt und nie umgeleitet:

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- PAR wird nur gelesen, wenn der Körper `application/x-www-form-urlencoded` ist; jeder andere Körper wird abgelehnt. Eine angegebene Länge über 32 KiB überlässt man dem Endpunkt, der 413 antwortet; ein Körper ohne angegebene Länge wird bis 32 KiB gelesen und darüber abgelehnt. Nach dem Lesen wird der Körper wiederhergestellt.

Ablehnungen, die die Endpunkte nach der Wahl der Organisation ohnehin aussprachen (keine Mitgliedschaft, eine Client-Beschränkung, eine deaktivierte Organisation), bleiben unverändert.

### Organisations-Branding {#organization-branding}

`Organization.BrandingJson` wird von `OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)` Feld für Feld über das darunterliegende Branding gelegt. Auf einer Anmeldeseite ist das das Branding des Mandanten, darüber das [Branding-Set](branding#branding-sets) des Clients, wenn die Seite eines hat. Die Methode gibt ein neues `JsonObject` zurück und verändert ihre Eingabe nicht. Die Regeln:

- Ein Schlüssel, der null ist oder fehlt, erbt den darunterliegenden Wert.
- Unbekannte Schlüssel werden ignoriert. Schlüssel werden ohne Beachtung der Groß-/Kleinschreibung zugeordnet.
- Ein Wert mit der falschen JSON-Art für seinen Schlüssel behält nur für diesen Schlüssel den darunterliegenden Wert.
- `languages` ersetzt die darunterliegende Liste; sie wird nicht zusammengeführt.
- Ein `BrandingJson`, das fehlerhaft oder kein JSON-Objekt ist, ändert nichts.
- `showRegistration` kann von einer Organisation nicht gesetzt werden; es behält immer den darunterliegenden Wert.

Eine Organisation darf die Branding-Optionen der Login-App setzen (siehe [Branding](branding)) sowie die fünf E-Mail-Farben (`emailBg`, `emailHeaderColor`, `emailCardBg`, `emailFooterColor`, `emailLogoBg`).

### Die Boot-Nutzlast der Anmeldeseite {#the-login-boot-payload}

`LoginBootPayloadBuilder` führt eine Auflösung für die Anmeldeseite durch und liefert `{ branding, providers, organization }`: das zusammengeführte Branding (das des Mandanten, dann das [Branding-Set](branding#branding-sets) des Clients, dann das der Organisation), die Anbieterliste dieser Organisation und `organization` als `{ id, slug, name }` oder `null`. `MapAuthagonalLoginFallback()` liefert die `index.html` der Login-App mit dieser Nutzlast aus, eingebettet als `<script type="application/json" id="authagonal-boot">` unmittelbar vor `</head>`; der eigenständige Server ruft sie auf. Siehe [Branding](branding#organisation-name).

## Die Claims {#the-claims}

Sowohl im ID-Token als auch im Access Token:

| Claim | Wert | Scope |
|---|---|---|
| `org_id` | `Organization.Id` | keiner; immer vorhanden, wenn das Subjekt eine Organisation hat |
| `org_slug` | `Organization.Slug` | keiner; immer vorhanden, wenn die Organisation ein realer Datensatz ist |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` und `org_slug` sind bewusst nicht an einen Scope gebunden.** Sie sind Autorisierungskontext, keine Profildaten: Sie sagen, für welchen Kunden das Token handeln darf. Das ist das Erste, was ein Resource Server für mehrere Kunden prüft, noch bevor er entschieden hat, ob ihn ein Name interessiert, und oft bei einem Token, das überhaupt kein Profil angefordert hat. Unter einer `profile`-Bindung erhielt ein reiner API-Client, der nur `openid` anforderte, ein Token ohne Organisation, und das liest sich wie „gehört niemandem“: Der Resource Server weist entweder einen legitimen Aufrufer ab oder behandelt das Token als nicht eingegrenzt und liefert damit die Daten jedes Kunden aus. Der zweite Fehler ist stumm, und er ist der, auf den es ankommt.

Sie ohne Bindung herauszugeben, legt nichts offen, was der Client nicht bereits festgestellt hatte: Er hat die Organisation gewählt, oder er ist auf eine beschränkt. `org_name` behält die `profile`-Bindung, weil es Darstellung ist und nichts darauf autorisieren sollte.

Ein Konto ohne Organisation gibt keinen der drei aus; ein Token, das bisher keine Organisations-Claims trug, trägt also auch jetzt keine.

Alle drei sind reserviert: Weder die `UserClaims`-Liste eines Scopes noch ein eigenes Benutzerattribut kann sie erzeugen oder überschreiben. Das ist am wichtigsten für `org_slug`, den stabilen Schlüssel, den eine Relying Party mit der Kundeninstanz vergleicht, die sie bedient. Ein selbst behaupteter Wert wäre die Antwort auf genau diesen Vergleich.

Ein Konto, dessen Organisations-ID auf keinen Datensatz verweist, gibt nur `org_id` aus. Ein fehlendes `org_slug` bedeutet „es gibt keinen Slug“, niemals „zurückgehalten“.

**Prüfen Sie `org_id` in Ihrer Anwendung:**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo, Introspection und Token Exchange {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** beantwortet `org_id`, `org_slug`, `org_name` und `roles` aus dem **vorgelegten Token**, nicht aus dem Benutzerdatensatz. `org_id` und `org_slug` werden immer dann zurückgegeben, wenn das Token sie trägt und die Organisation noch für die Person gilt (siehe [Refresh](#refresh)), ohne Scope-Bindung, aus demselben Grund, aus dem sie im Token selbst nicht gebunden sind; `org_name` erfordert `profile`. Das ist die einzige Quelle, die richtig sein kann, sobald ein Benutzer mehreren Organisationen angehören kann: Das Konto trägt einen Standardwert, während das Token die Organisation nennt, für die der Grant tatsächlich ausgestellt wurde. Profilfelder (`email`, `name`, `phone_number`) bleiben aktuell: Das sind die gegenwärtigen Angaben des Subjekts, und genau dafür ist Userinfo da.

Eine Neukennzeichnung eines Kontos ändert also nicht, was Userinfo über ein bereits ausgestelltes Token sagt, und ein Benutzer, der bei Organisation B angemeldet ist, bekommt von demselben Server, der B in sein ID-Token geschrieben hat, nie `org_id` A gemeldet.

**`/connect/introspect`** enthält `org_id` und `org_slug`, wenn das Token sie trägt und die Organisation noch für die Person gilt. Ein Resource Server, der das JWT selbst validiert, liest sie aus dem Token; einer, der stattdessen Introspection verwendet, erhält jetzt dieselbe Antwort.

**RFC 8693 Token Exchange** überträgt `org_id`, `org_slug` und `org_name` vom Subject Token auf das getauschte Token und setzt die `RestrictedToOrganizationIds` des **tauschenden** Clients ihnen gegenüber durch: Ein Client, der für einen Kunden registriert ist, kann weder das Token eines anderen Kunden tauschen noch ein Token, das überhaupt keine Organisation trägt. Weil `org_id` nicht gebunden ist, funktioniert diese Prüfung auch für ein Resource-Server-Token, das ohne den Scope `profile` ausgestellt wurde: Unter der alten Bindung sah ein solches Token nicht zugeordnet aus, und einem beschränkten Client wurde sein eigener Datenverkehr verweigert. Eine Ablehnung lautet `invalid_target`, passend zu den anderen Ablehnungen durch Zielrichtlinien auf diesem Pfad. Ein Austausch ist eine Projektion einer bestehenden Sitzung, und eine Projektion, die die Organisation verlöre, für die sie handelte, wäre nicht enger, sondern nicht zugeordnet. Ein `ITokenExchangeSubjectTransformer` eines Hosts kann den Austausch weiterhin bewusst an eine andere Organisation binden (dafür sind kontextgebundene Austausche da), muss das aber ausdrücklich tun.

Eine Organisation, die der Transformer bindet, also eine, die er auf das Subject setzt und die sich von der unterscheidet, die das Subject trug, als es dem Transformer übergeben wurde, ist die Entscheidung des Hosts und nicht eine Frage dessen, ob sie für die Person gilt, und das getauschte Token hält das im Claim `org_bound_by_host` fest. `/connect/userinfo` und `/connect/introspect` geben die Organisation eines solchen Tokens so an, wie das Token sie nennt, ohne die oben beschriebene Prüfung der Mitgliedschaft: auch dann, wenn die Organisation eine Mitgliedschaft verlangt, die die Person nicht hat, und wenn es zu der ID keinen Organisationsdatensatz gibt. **Für das Beenden einer gebundenen Organisation ist der Host verantwortlich**: Nichts, was mit einer Mitgliedschaft oder mit der Organisation geschieht, nimmt sie aus den Antworten über ein bereits ausgestelltes Token, das sie nennt, bis es abläuft oder widerrufen wird. Kein benutzerdefiniertes Attribut, kein Scope-Claim, kein Attribut des Transformers und kein Client kann den Claim auf ein Token setzen oder davon entfernen, und keiner der beiden Endpunkte gibt ihn zurück. Er wird nicht gesetzt, wenn der Transformer die Organisation unverändert lässt. Slug und Namen der Organisation, die er bindet, setzt der Transformer selbst: Ein `org_slug` oder `org_name`, den er so lässt, wie er ihm übergeben wurde, fehlt im getauschten Token. Beurteilt wird das nach dem Wert: Hat die gebundene Organisation genau denselben Namen wie die übergebene, trägt das Token also kein `org_name`. Rollen und Gruppen bleiben so, wie sie übergeben wurden, auch die in der Organisation gehaltenen, von der weg gebunden wurde; ein Transformer, der eine andere Organisation bindet, setzt sie deshalb selbst. Ein weiterer Austausch eines solchen Tokens übernimmt den Claim nicht: Die Mitgliedschaft wird erneut gelesen, wie bei jedem Subject Token, sodass eine Organisation, die für die Person nicht gilt, dabei entfällt, sofern der Transformer sie nicht erneut bindet.

Ein Austausch gibt für die Organisation nur das, was ein Refresh des Subject Token in diesem Moment geben würde; die Mitgliedschaft wird also erneut gelesen. Wurde die Person inzwischen in der Organisation gesperrt oder aus ihr entfernt, wurde die Organisation deaktiviert oder gelöscht, oder verlangt sie eine Mitgliedschaft für Token und die Person hat keine mehr, trägt das neue Token weder `org_id` noch `org_slug` oder `org_name`, und ein auf Organisationen beschränkter Client wird mit `invalid_target` abgewiesen. Rollen und Gruppen, die das Konto nicht mehr hat, entfallen, ebenso ein Scope, der nur einer Rolle offensteht, die es nicht mehr hat; eine Anfrage, die einen solchen Scope nennt, wird mit `invalid_scope` abgewiesen. Die Prüfung ist `IOidcSubjectResolver.ResolveExchangeStandingAsync`: Der User-Store-Resolver der Bibliothek implementiert sie, und ein Host mit eigenem Resolver implementiert sie ebenfalls, sonst übernehmen seine Austausche diese Claims ungeprüft aus dem Subject Token.

## Refresh {#refresh}

Die Organisation, für die ein Grant ausgestellt wurde, wird über jede Refresh-Rotation mitgeführt und bei jeder erneut geprüft. Drei Dinge werden daher bei der nächsten Rotation wirksam, statt den Ablauf der Refresh-Lebensdauer abzuwarten:

- das Entfernen oder Sperren einer Mitgliedschaft,
- das Deaktivieren einer Organisation (`Enabled = false`),
- das Einengen der `RestrictedToOrganizationIds` eines Clients.

**Jedes davon lehnt den Refresh ab; keines widerruft den Grant.** Das vorgelegte Refresh Token bleibt unverbraucht und die Familie intakt; die Kette bleibt also ablehnbar, solange die Bedingung besteht, und läuft weiter, sobald sie nicht mehr besteht: Wird eine Mitgliedschaft wiederhergestellt oder eine Organisation wieder aktiviert, kehrt die Sitzung ohne erneute Anmeldung zurück. Der Grant läuft weiterhin nach seiner eigenen absoluten Lebensdauer ab. Das ist dieselbe Form wie bei einem deaktivierten Benutzer, dessen Refreshes abgelehnt werden, solange `IsActive` false ist.

Beim ersten der drei gibt es eine Ausnahme. Eine Organisation, bei der [`RequireMembershipForTokens`](#turning-the-membership-gate-off) ausgeschaltet ist, lehnt nichts wegen einer Mitgliedschaft ab: Wurde sie ausdrücklich ausgewählt, nennen neue Token und Refreshes sie weiterhin für eine Person, die inzwischen gesperrt oder entfernt wurde, ohne die Rollen der Mitgliedschaft. `/connect/userinfo` und `/connect/introspect` lassen sie weg, solange eine Zeile `suspended` oder `removed` vorhanden ist; nach einer Entfernung, bei der die Zeile gelöscht wurde, geben sie die Organisation weiterhin an.

Um eine Sitzung tatsächlich zu beenden, widerrufen Sie den Grant: `POST /connect/revocation` mit dem Refresh Token oder `GrantRevocation` auf Host-Seite. Das Deaktivieren einer Organisation ist eine Sperre, kein Widerruf.

Ein Grant, der die Organisation des Kontos lediglich geerbt hat, wird stattdessen bei jeder Rotation neu abgeleitet, sodass eine Neukennzeichnung des Kontos weiterhin wirksam wird. Das gilt auch für eine Sperre oder Entfernung: Der Refresh gelingt, und die neuen Token tragen kein `org_id`. Ein Client, der auf zwei oder mehr Organisationen beschränkt ist, bildet die Ausnahme: Ist keine Organisation mehr abzuleiten, gibt es nichts, womit sich zwischen ihnen wählen ließe, und der Refresh wird mit `400 invalid_grant` abgelehnt, solange dieser Zustand andauert.

Bereits ausgestellte Zugriffstoken ändern sich durch eine Sperre oder Entfernung nicht: Ein Resource Server, der ein Token selbst prüft, liest `org_id` daraus, bis es abläuft. `/connect/userinfo` und `/connect/introspect` lesen die Mitgliedschaft erneut, wie es der Token Exchange tut, und lassen `org_id`, `org_slug` und `org_name` weg, sobald die Organisation nicht mehr für die Person gilt, es sei denn, der Host [hat sie bei einem Token Exchange gebunden](#userinfo-introspection-and-token-exchange). Das Token bleibt für die Person gültig. Bei einem gelöschten Konto weist Userinfo das Token ab, und die Introspektion meldet es weiterhin als aktiv, lässt aber `org_id` und `org_slug` unter denselben Bedingungen weg. Hat Ihr Host einen eigenen `IOidcSubjectResolver`, implementieren Sie darauf `ResolveExchangeStandingAsync`. Ohne diese Methode geben Userinfo und Introspektion die im Token genannte Organisation an, auch nachdem die Person darin gesperrt oder daraus entfernt wurde.

**Der Wechsel der Organisation ist eine neue Autorisierungsanfrage**, kein Refresh. Senden Sie `/connect/authorize` erneut mit einer anderen `organization`; die bestehende Sitzung wird wiederverwendet, es gibt also keine zweite Anmeldung, und ein neuer Grant beginnt. Erwarten Sie nicht, dass der Refresh-Endpunkt die Organisation wechselt: Er hat weder einen User Agent noch eine Zustimmung, und der Grant hält die Scopes fest, die für die Organisation genehmigt wurden, für die er ausgestellt wurde.

## Die Mitgliedschaftsprüfung abschalten {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

Standardmäßig eingeschaltet. Schalten Sie sie für ein Deployment ab, das Organisationen für Branding und Routing statt für die Zugriffssteuerung verwendet: Dann erhält jeder, der die Organisation benennen kann, ein Token für sie. Eine Organisation, deren Mitgliedschaft nur beratenden Charakter hat, ist keine Grenze; treffen Sie diese Entscheidung bewusst.

## Eine Ausstellung über einen Host-Hook ablehnen {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` wird unmittelbar ausgelöst, bevor die Grants `authorization_code`, `refresh_token` und `device_code` etwas ausstellen, mit dem aufgelösten Subjekt:

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

Eine ausgelöste Ausnahme lehnt die Ausstellung mit `access_denied` ab, mit der Meldung der Ausnahme als `error_description`; lösen Sie stattdessen eine `ProtocolTokenException` aus, benennen Sie Ihren eigenen OAuth-Fehler. Auf dem Refresh-Pfad läuft die Prüfung **vor** der Rotation; eine Ablehnung lässt das vorgelegte Refresh Token also unverbraucht und die Familie intakt: „Jetzt gerade nicht“ heißt nicht „diese Sitzung beenden“.

Es ist ein Default-Interface-Member; ein bestehender `IAuthHook`, der ihn nicht überschreibt, ist also nicht betroffen. Die beiden agentischen Ausstellungen (`client_credentials` und Token Exchange, jeweils mit einem Agentenprofil) lösen ihn genau so aus wie zuvor.

## Ablehnungen {#refusals}

| Bedingung | Fehler |
|---|---|
| Zwei Selektoren, die verschiedene Organisationen benennen | `invalid_request` |
| Ein beliebiger Selektor wiederholt | `invalid_request` (direkt ausgeliefert, nicht an `redirect_uri` zurückgegeben) |
| Die benannte Organisation existiert nicht | `access_denied` |
| Die Organisation ist deaktiviert | `access_denied` |
| Der Client ist für diese Organisation nicht zugelassen | `access_denied` |
| Der Benutzer ist kein aktives Mitglied (explizite Auswahl) | `access_denied` |
| Der Client bedient mehrere Organisationen, die Anfrage hat keine benannt | `account_selection_required` |

## Device Flow {#device-flow}

Der Device-Grant hat keine Autorisierungsanfrage, die einen Parameter tragen könnte; er fällt daher auf die Client-Beschränkung und dann auf den Standardwert des Kontos zurück. Ein Device-Client, der an eine Organisation gebunden sein muss, sollte mit einem `RestrictedToOrganizationIds` mit einem einzigen Eintrag registriert werden.

## Ein bestehendes Deployment aktualisieren {#upgrading-an-existing-deployment}

Nichts ändert sich, solange keine Organisation existiert. Ohne Datensätze gilt:

- keine Anfrage kann eine Organisation auswählen,
- keine Mitgliedschaftsprüfung greift,
- ein Konto mit einer bestehenden `OrganizationId` gibt `org_id` weiterhin aus dem Benutzerdatensatz aus, genau wie bisher,
- ein Token für einen Benutzer ohne Organisation trägt keinen der drei Claims,
- rollengebundene Scopes werden bei der Autorisierung wie bisher allein gegen die eigenen Rollen des Kontos gefiltert,
- es werden keine Organisationsereignisse aufgezeichnet oder zugestellt, und es existiert keine Tabelle dafür, bis ein Host `AddAuthagonalOrganizationEvents` aufruft.

Eine von einer früheren Version entfernte Mitgliedschaft hat die `OrganizationId` des Kontos stehen lassen, und ein solches Konto lässt sich nicht von einem unterscheiden, das nie eine Mitgliedschaft hatte. Damit es diese Organisation nicht mehr trägt, fügen Sie die Mitgliedschaft wieder als `suspended` hinzu.

Sobald Sie Organisationen anlegen, gewähren Sie Mitgliedschaften, **bevor** Sie einen Client oder eine Relying Party auf eine davon ausrichten: Eine explizite Auswahl verlangt eine aktive Mitgliedschaft, und ein Kunde, dessen Benutzer Datensätze, aber keine Mitgliedschaften haben, wird abgelehnt.

Anmelderegeln und Registrierungs-Domains sind aus, bis sie konfiguriert werden. Ohne sie antworten jede Anmeldung, Registrierung und jedes Zurücksetzen des Passworts wie zuvor, der Claim `sign_in_method` der Sitzung ändert kein Token, und eine vorher gespeicherte Organisation oder Verbindung wird ohne Regel und ohne Registrierungs-Domains gelesen.

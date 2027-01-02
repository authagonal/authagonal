---
layout: default
title: SCIM-2.0-Provisionierung
nav_order: 13
locale: de
---

# SCIM-2.0-Provisionierung

Authagonal unterstützt SCIM 2.0 (System for Cross-domain Identity Management) für die automatisierte Benutzerprovisionierung aus Enterprise-Identitätsprovidern wie Microsoft Entra ID, Okta und OneLogin.

## Überblick {#overview}

SCIM ist ein Protokoll für die eingehende Provisionierung: Ihr Identitätsprovider überträgt Änderungen an Benutzern und Gruppen an Authagonal. Das ergänzt die bestehende ausgehende TCC-Provisionierung (Try-Confirm-Cancel), die Benutzer in nachgelagerte Anwendungen überträgt.

**Unterstützte Operationen:**
- Benutzer-CRUD (Anlegen, Lesen, Aktualisieren und Löschen: weiche Deaktivierung oder, im [Organisationsgeltungsbereich](#organization-scoped-scim), Entfernen aus der Organisation)
- Gruppen-CRUD mit Mitgliederverwaltung
- Filterung (Operatoren `eq` und `co` auf `userName`, `externalId`, `displayName`)
- Paginierung: cursorbasiert (`cursor`/`nextCursor`) für Benutzer und Gruppen; `startIndex` wird bei Gruppen und bei organisationsbezogenen Benutzern weiterhin akzeptiert, aber nicht ausgewiesen
- PATCH für Teilaktualisierungen (einschließlich Deaktivierung per `active=false`)
- Zuordnung von Gruppen zu Rollen, aufgelöst bei der Token-Ausstellung

**Nicht unterstützt:** Bulk-Operationen, Sortierung, ETags, Passwortverwaltung über SCIM.

Ein Token ist seinem SCIM-Client zugeordnet: Ein Benutzer oder eine Gruppe, die von einem Client angelegt wurde, ist für jeden anderen unsichtbar (404). Ein [organisationsbezogener](#organization-scoped-scim) Berechtigungsnachweis ist stattdessen einer Organisation zugeordnet.

## Ein SCIM-Token erzeugen {#generating-a-scim-token}

SCIM-Endpunkte werden mit statischen Bearer Tokens authentifiziert oder mit dem Token eines [externen Issuers](#external-issuers). Erzeugen Sie Tokens über die Admin-API:

```http
POST /api/v1/scim/tokens
Authorization: Bearer {admin-token}
Content-Type: application/json

{
  "clientId": "your-client-id",
  "description": "Entra ID SCIM token",
  "expiresInDays": 365,
  "organizationId": "org_acme",
  "allowedEmailDomains": ["acme.example", "acme-eu.example"]
}
```

Die Antwort enthält das Token im Rohformat **ein einziges Mal**. Es wird als SHA-256-Hash gespeichert und lässt sich später nicht wiederherstellen; bewahren Sie es daher sicher auf:

```json
{
  "tokenId": "abc123",
  "clientId": "your-client-id",
  "token": "base64-encoded-token",
  "description": "Entra ID SCIM token",
  "createdAt": "2024-01-01T00:00:00Z",
  "expiresAt": "2025-01-01T00:00:00Z",
  "organizationId": "org_acme",
  "allowedEmailDomains": ["acme.example", "acme-eu.example"]
}
```

Lassen Sie `expiresInDays` weg (oder übergeben Sie `0`), um ein Token ohne Ablaufdatum zu erhalten.

### Die Benutzer eines Connectors mit einer Organisation kennzeichnen {#tagging-a-connectors-users-with-an-organization}

`organizationId` ist optional. Ist es gesetzt, wird jeder über dieses Token provisionierte Benutzer mit dieser
`OrganizationId` geschrieben, die in seinen Tokens als Claim `org_id` ausgegeben wird. SCIM bietet einem Connector
keine Möglichkeit mitzuteilen, welchen Ihrer Kunden er synchronisiert: Das SCIM-Kernschema definiert kein
Organisationsattribut, und die Enterprise-Erweiterung ist nicht implementiert (siehe *Schema-Unterstützung* weiter unten).
Die Bindung an den Berechtigungsnachweis beantwortet diese Frage, ohne einen eigenen OAuth-Client pro Kunde zu benötigen.

Lassen Sie es weg, bleiben die Benutzer ohne Kennzeichnung; so verhielt sich jedes Token, bevor es diese Option gab. Aus der
Client-ID wird niemals etwas abgeleitet.

Zwei Regeln:

- **Nur beim Anlegen.** Eine spätere Synchronisierung über ein anders gekennzeichnetes Token kennzeichnet ein bestehendes Konto nicht neu.
- **Die Kennzeichnung geht der Provisionierung voraus.** Eine TCC-Antwort auf `/try` füllt nur eine noch leere Organisation
  (siehe [Provisionierung](provisioning.md)). Eine explizite Bindung am Berechtigungsnachweis hat daher Vorrang, und die Nutzlast
  von `/try` enthält den gebundenen Wert, sodass eine nachgelagerte Anwendung erkennen kann, von welchem Kunden die Synchronisierung stammt.

Wenn `organizationId` eine existierende [Organisation](organizations) benennt, schreibt das Anlegen zusätzlich eine `active`-Mitgliedschaft in dieser Organisation (ohne Rollen) und protokolliert `scim.organization_member_added`. So wird dem Benutzer anschließend nicht von der Mitgliedschaftsprüfung der Organisation ein Token verweigert. Eine ID, die keine Organisation benennt, bleibt eine bloße `org_id`-Kennzeichnung; so verhalten sich Tokens, die vor der Einführung von Organisationen ausgestellt wurden. Wie die Kennzeichnung wird auch die Mitgliedschaft nur beim Anlegen geschrieben.

> **Kennzeichnung ist keine Isolation.** Die Eigentümerschaft wird pro **Client** durchgesetzt, nicht pro Token. Zwei Tokens,
> die für denselben Client ausgestellt wurden, sind eine Identität mit zwei Secrets, und jedes kann lesen, umbenennen, deaktivieren
> und löschen, was das andere angelegt hat. Das ist unproblematisch, solange eine Partei alle hält. Halten einander nicht
> vertrauende Connectors ein eigenes, geben Sie jedem einen eigenen Client und lassen Sie die Tokens clientbezogen.
> [Organisationsbezogene](#organization-scoped-scim) Tokens isolieren Connectors nur, wenn sie zu verschiedenen
> Organisationen gehören: zwei Tokens derselben Organisation teilen sich jedes Mitglied und jede Gruppe, für welchen Client auch immer sie ausgestellt sind.

### Begrenzen, welche Identitäten ein Connector anlegen darf {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` ist die einzige Steuerung darüber, **welche** Benutzer ein SCIM-Berechtigungsnachweis provisionieren kann. Setzen Sie es.

Wenn Sie es weglassen, entsteht ein uneingeschränktes Token, und uneingeschränkt reicht weiter, als es klingt. Ein Benutzer, den ein client-bezogenes Token anlegt,
wird mit `EmailConfirmed = true` geschrieben (die Adresse gilt ab diesem Moment als nachgewiesen). Ein uneingeschränkter
Connector kann also `ceo@some-other-company.example` als vorab verifiziertes Konto anlegen. Meldet sich der tatsächliche Inhaber
später über Föderation an, wird ein Datensatz ohne bestehende externe Anmeldungen übernommen statt abgelehnt, sodass seine Anmeldung an
dieses Konto gebunden wird. Und weil `ScimProvisionedByClientId` weiterhin den Connector benennt, der es angelegt hat, behält dieser
Connector die volle Eigentümerschaft am Objekt: Er kann das Profil lesen, den `userName` umbenennen, das Konto deaktivieren (was jeden
Grant widerruft) oder es löschen. Das Löschen entfernt die Passkeys und Gruppenmitgliedschaften des Benutzers und markiert die Zeile
mit einem Tombstone, sodass der legitime Connector für diese Domain bei jeder Operation 404 erhält.

Für ein Token ohne dieses Feld wird beim Ausstellen eine Warnung mit der Token-ID protokolliert.

Geben Sie reine Domains an (`acme.example`, nicht `@acme.example` und keine Adresse). Ein Wert, der niemals passen kann, wird abgelehnt
statt gespeichert, denn eine Begrenzung, die nichts zulässt, sieht genauso aus wie ein falsch konfigurierter Connector.

Betreiber können eine Begrenzung auch in der Konfiguration setzen:

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

Beide werden **geschnitten**, und eine leere Liste aus einer der beiden Quellen bedeutet „keine Begrenzung aus dieser Quelle“. Sind
beide leer, ist das Token also uneingeschränkt; ist nur eine gesetzt, gilt sie für sich allein; und sind beide gesetzt, sind nur
Domains zulässig, die in beiden stehen: Das Ausstellen eines Tokens kann die konfigurierte Begrenzung eines Betreibers einengen, aber nie erweitern.
Sind beide gesetzt und haben keine Domain gemeinsam, erlaubt das Token keine einzige Adresse, und das Ausstellen eines solchen Tokens
wird mit `400 invalid_request` abgelehnt. (Nach einer Änderung der konfigurierten Begrenzung wird ein zuvor ausgestelltes Token nur dann für jede Adresse abgewiesen, wenn es eine eigene Begrenzung hat, die mit der neuen keine Domain gemeinsam hat; andernfalls funktioniert es weiter, und zwar für die Domains, die beide Begrenzungen erlauben, oder, wenn nur eine der beiden gesetzt ist, für diese.)

Die Begrenzung wird beim Anlegen, bei `PUT` und bei `PATCH` gleichermaßen durchgesetzt, sodass eine Umbenennung ein Konto nicht in eine
Domain verschieben kann, die der Berechtigungsnachweis nicht provisionieren darf.

### Tokens auflisten {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### Ein Token widerrufen {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## Ihren Identitätsprovider konfigurieren {#configuring-your-identity-provider}

### Mandanten-URL {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### Authentifizierung {#authentication}

Verwenden Sie **OAuth Bearer Token** mit dem oben erzeugten Token, oder akzeptieren Sie das eigene Token des Identitätsproviders ([Externe Issuer](#external-issuers)).

### Microsoft Entra ID {#microsoft-entra-id}

1. Gehen Sie im Azure-Portal zu **Enterprise Applications** > Ihre App > **Provisioning**
2. Setzen Sie Provisioning Mode auf **Automatic**
3. Tragen Sie als Tenant URL `https://your-instance/scim/v2` ein
4. Tragen Sie als Secret Token das Rohtoken aus dem Erzeugungsschritt ein
5. Klicken Sie zur Überprüfung auf **Test Connection**
6. Konfigurieren Sie die Attributzuordnungen (siehe unten)

### Okta {#okta}

1. Gehen Sie in der Okta-Admin-Konsole zu **Applications** > Ihre App > **Provisioning**
2. Aktivieren Sie den **SCIM connector**
3. Setzen Sie die Base URL auf `https://your-instance/scim/v2`
4. Setzen Sie den Authentication Mode auf **HTTP Header**
5. Tragen Sie das Bearer Token ein

### OneLogin {#onelogin}

1. Gehen Sie in der OneLogin-Administration zu **Applications** > Ihre App > **Provisioning**
2. Aktivieren Sie die Provisionierung
3. Setzen Sie die SCIM Base URL auf `https://your-instance/scim/v2`
4. Setzen Sie das SCIM Bearer Token

## SCIM-Endpunkte {#scim-endpoints}

| Methode | Pfad | Beschreibung |
|--------|------|-------------|
| GET | `/scim/v2/Users` | Benutzer auflisten/filtern |
| GET | `/scim/v2/Users/{id}` | Einen Benutzer abrufen |
| POST | `/scim/v2/Users` | Einen Benutzer anlegen |
| PUT | `/scim/v2/Users/{id}` | Einen Benutzer ersetzen |
| PATCH | `/scim/v2/Users/{id}` | Teilaktualisierung |
| DELETE | `/scim/v2/Users/{id}` | Tombstone (deaktiviert; ein späteres GET liefert 404). Im Organisationsgeltungsbereich wird das Mitglied entfernt |
| GET | `/scim/v2/Groups` | Gruppen auflisten/filtern |
| GET | `/scim/v2/Groups/{id}` | Eine Gruppe abrufen |
| POST | `/scim/v2/Groups` | Eine Gruppe anlegen |
| PUT | `/scim/v2/Groups/{id}` | Eine Gruppe ersetzen |
| PATCH | `/scim/v2/Groups/{id}` | Mitglieder hinzufügen/entfernen |
| DELETE | `/scim/v2/Groups/{id}` | Eine Gruppe löschen |
| GET | `/scim/v2/ServiceProviderConfig` | Fähigkeiten |
| GET | `/scim/v2/Schemas` | Schemadefinitionen |
| GET | `/scim/v2/ResourceTypes` | Ressourcentypen |

Jeder Endpunkt ist zusätzlich ohne das Segment `/v2` erreichbar (z. B. `/scim/Users`), für Identitätsprovider, die ihren eigenen Pfad anhängen. Die Discovery-Endpunkte (`ServiceProviderConfig`, `Schemas`, `ResourceTypes` sowie die bloßen Basis-URLs `/scim/` und `/scim/v2/`, die die ServiceProviderConfig zurückgeben) sind anonym zugänglich; alles andere erfordert ein SCIM-Bearer-Token.

Benutzer- und Gruppenendpunkte sind auf 200 Anfragen pro Minute und SCIM-Client, im Organisationsgeltungsbereich pro Organisation, begrenzt; darüber hinausgehende Anfragen erhalten einen SCIM-Fehler mit Status `429`.

## Attributzuordnung {#attribute-mapping}

### Benutzerattribute {#user-attributes}

| SCIM-Attribut | Authagonal-Feld |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (ersatzweise `locale`) | `Locale` |

### Gruppenattribute {#group-attributes}

| SCIM-Attribut | Authagonal-Feld |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### Schema-Unterstützung {#schema-support}

Nur die SCIM-2.0-Kernschemata `User` und `Group` (RFC 7643). Die Tabellen oben sind der vollständige unterstützte Umfang.

Die **Enterprise-Benutzererweiterung ist nicht implementiert**. `employeeNumber`, `costCenter`, `organization`,
`division`, `department` und `manager` werden daher angenommen und ignoriert statt gespeichert, und zwar beim Anlegen, Ersetzen und
bei PATCH gleichermaßen. Entra und Okta ordnen mehrere davon in ihren Standard-Attributzuordnungen zu, ein unveränderter Connector
muss sie also nicht entfernen. (Vor 0.27.0 wurde ein PATCH, der eines davon enthielt, GANZ mit
`400 invalidPath` abgelehnt. Dadurch schlug jede inkrementelle Synchronisierung fehl, während das Anlegen gelang, und eine
Deprovisionierung per `active: false` konnte an einem unbeteiligten Attribut hängen bleiben.)

Die Lockerung ist eng gefasst: Ein falsch geschriebener KERN-Pfad wie `name.givenNam` liefert einem clientbezogenen Token weiterhin `400`, und
schreibgeschützte Attribute (`id`, `meta`, `groups`) behalten ihre Ablehnung wegen `mutability`.

Eine PATCH-Operation ohne `path` wendet jedes oben aufgeführte Attribut an, das ihr `value` nennt, auch `emails` (wenn kein `userName` angegeben ist), `displayName` (wenn weder `name.givenName` noch `name.familyName` angegeben ist) und als `name.givenName` geschriebene Namen. Ein Attribut in einem solchen Wert, das der Server nicht kennt, auch ein falsch geschriebenes, wird ignoriert: Der Rest des Werts wird angewendet, und die Antwort ist `200`. Ein falsch geschriebenes oder unbekanntes Kernattribut, das in einem `path` genannt wird, wird stattdessen mit `400 invalidPath` beantwortet, außer bei einem Benutzer unter einem organisationsbezogenen Token, wo es auch dort ignoriert wird. Bei einem `add` ohne `path` ändert ein `emails`-Eintrag die Adresse des Kontos nur, wenn er primär ist, den Typ `work` oder keinen Typ hat; eine andere Adresse lässt sie unverändert. Ein `emails`-Wert, der keine Adresse nennt (eine leere Zeichenfolge oder ein leeres Array, oder Einträge, deren `value` fehlt, `null` oder leer ist), lässt die Adresse unverändert, und der Rest der Operation wird angewendet. Ein Zeichenfolgenattribut (`userName`, `externalId`, die Namensteile, `displayName`, `preferredLanguage`, `locale`) mit einem Wert, der keine Zeichenfolge ist, ein `emails`, das weder eine Zeichenfolge noch ein Array ist, ein `emails`-Eintrag, der kein Objekt ist, und ein `emails`-Eintrag mit einem `value` eines anderen Typs werden mit 400 `invalidValue` abgelehnt, mit und ohne `path`. Für `null` gilt etwas anderes: Bei `emails` oder einem Zeichenfolgenattribut wird es in einer Operation ohne `path` ignoriert und mit 400 abgelehnt, wenn ein `path` das Attribut nennt. `active` mit dem Wert `null` wird in beiden Fällen mit 400 abgelehnt. Die `members` einer Gruppe ändert nur eine Operation, deren `path` sie nennt; dort wird ein Eintrag, der kein Objekt ist, mit 400 `invalidValue` abgelehnt.

Beachten Sie, dass das Enterprise-Attribut `organization` **nicht** zur `org_id` des Benutzers wird. Dieser Wert wird vom eigenen
Identitätsprovider des Kunden behauptet, während die oben beschriebene Bindung am Berechtigungsnachweis vom Betreiber gesetzt wird;
verwenden Sie stattdessen `organizationId` am Token.

## Details zum Verhalten {#behavior-details}

### Anlegen von Benutzern {#user-creation}
- Per SCIM provisionierte Benutzer werden mit `EmailConfirmed = true` angelegt (nur SSO, kein Passwort).
- Das Feld `ScimProvisionedByClientId` hält fest, welcher SCIM-Client den Benutzer angelegt hat.
- Sind für den Client `ProvisioningApps` konfiguriert, wird die TCC-Provisionierung automatisch ausgelöst. Lehnt die Provisionierung den Benutzer ab, wird das Anlegen per SCIM zurückgerollt, und die Antwort ist ein SCIM-`400` mit `scimType: invalidValue` und einer festen Meldung (der eigene Text der nachgelagerten Anwendung wird dem SCIM-Client bewusst nicht weitergegeben).
- Das Anlegen eines Benutzers, dessen `userName` oder `externalId` bereits existiert, liefert einen SCIM-Konflikt `409`. Änderungen der E-Mail-Adresse per PUT oder PATCH werden auf dieselbe Weise auf Konflikte geprüft. Eine geänderte Adresse muss außerdem [nachgewiesen](#a-change-of-address) werden, bevor sich das Konto wieder öffnet.

Das Anlegen und Deaktivieren von Benutzern wie hier beschrieben gilt für ein client-bezogenes Token. Zur anderen Art siehe [Organisationsbezogenes SCIM](#organization-scoped-scim).
- Der `externalId`-Index wird nach dem Konto geschrieben. Eine Anfrage, die dazwischen abgebrochen ist, wird durch erneutes Senden abgeschlossen: ein `PUT` oder `PATCH` wie gewohnt, und ein `POST`, obwohl er weiterhin mit `409` auf den `userName` antwortet. Nimmt ein anderes Konto die `externalId` zwischen der Prüfung und diesem Schreiben in Anspruch, lautet die Antwort `409`, und das Konto wird in seinen vorherigen Zustand zurückversetzt, bevor ein Grant widerrufen, ein Hook ausgeführt oder ein Audit-Eintrag geschrieben wird. Eine Anfrage, die die `externalId` unverändert lässt, wird ihretwegen nicht abgelehnt: Ist ihre Indexzeile verloren gegangen und nimmt ein anderes Konto sie in diesem Moment in Anspruch, wird die Anfrage ausgeführt, und der Index bleibt beim anderen Konto. Ein `PUT` oder `PATCH`, nach dem das Konto deaktiviert ist, widerruft dessen Grants, auch wenn es schon deaktiviert war. Ein nach `externalId eq` gefiltertes `GET` antwortet nur, wo dieser Index und das Konto übereinstimmen. Hat etwas anderes als SCIM die `externalId` des Kontos geändert (etwa ein erneuter Migrationslauf), findet es nichts, weder unter dem alten noch unter dem neuen Wert, bis ein `PUT` mit dem neuen Wert oder ein beliebiges `PATCH` den Index schreibt.

### Deaktivieren von Benutzern {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` versieht die Ressource mit einem **Tombstone**: Es deaktiviert den Benutzer, behält den lokalen Datensatz und setzt `ScimDeletedAt`. Ein anschließendes `GET /scim/v2/Users/{id}` liefert **404**, wie RFC 7644 §3.6 es verlangt („the service provider MUST return a 404 for all operations associated with the previously deleted resource“). Bestätigen Sie eine Deprovisionierung nicht, indem Sie die Ressource zurücklesen und `active: false` erwarten. Das Lesen liefert 404, und genau das ist der Erfolg.
- Der Datensatz wird aufbewahrt statt gelöscht, damit eine Wiedereinstellung neu angelegt werden kann: Der Tombstone gibt den `userName`/die `externalId` frei, die eine neue Ressource benötigt, während das lokale Konto, sein Audit-Verlauf und seine Gruppenmitgliedschaften erhalten bleiben.
- Auch `PATCH` mit `active = false` deaktiviert den Benutzer.
- Deaktivierte Benutzer können sich weder per Passwort noch per SAML oder OIDC anmelden.
- Bei der Deaktivierung werden alle Grants (Refresh Tokens, Sitzungen) widerrufen.
- Die Deprovisionierung nachgelagerter Anwendungen wird nur durch `DELETE` ausgelöst; eine Deaktivierung per `PATCH` widerruft Grants, lässt nachgelagerte Anwendungen aber unberührt.
- Das Löschen des Kontos selbst (Admin-API, Bereinigung) entfernt die daran gebundenen Zeilen des `externalId`-Index, sodass die `externalId` wieder verwendet werden kann.

### Filterung {#filtering}
Die vollständige Filtergrammatik nach RFC 7644 §3.4.2.2 wird unterstützt.

**Operatoren:** `eq`, `ne`, `co`, `sw`, `ew`, `gt`, `ge`, `lt`, `le` und `pr` (Vorhandensein).
**Logisch:** `and`, `or`, `not (...)` mit Gruppierung durch Klammern. `and` bindet stärker als `or`.
**Pfade:** Unterattribute (`name.givenName`), mehrwertige Attribute (`emails.value`), Wertpfade (`emails[type eq "work"].value`) und Namen mit URN-Präfix (`urn:ietf:params:scim:schemas:core:2.0:User:userName`).

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

Die Semantik folgt dem RFC: Zeichenkettenvergleiche unterscheiden nicht zwischen Groß- und Kleinschreibung, ein mehrwertiges Attribut passt, wenn irgendein Element passt, und ein fehlendes Attribut macht jeden Vergleich außer `ne` falsch. Eingaben, die kein gültiger SCIM-Filter sind, werden mit `400` und `scimType: invalidFilter` abgelehnt, wobei das Problem benannt wird.

**Leistung.** `userName eq` und `externalId eq` (die Abfragen, die Entra und Okta vor jedem Anlegen oder Aktualisieren stellen) werden über indizierte Punktabfragen statt über einen Scan der Auflistung aufgelöst und bleiben daher bei jeder Benutzerzahl schnell. Jeder andere Filter wird beim Durchblättern der Benutzer des Clients ausgewertet, und zwar begrenzt: Personenbezogene Benutzerdaten sind im Ruhezustand verschlüsselt und nur über Blind Indexes durchsuchbar, sodass sich komplexere Prädikate nicht an den Speicher delegieren lassen. Bei Cursor-Paginierung wird `totalResults` **weggelassen**, solange `nextCursor` vorhanden ist, und ist die exakte Gesamtzahl, sobald `nextCursor` fehlt. Siehe Paginierung.

### Paginierung {#pagination}
Benutzerauflistungen verwenden **Cursor-Paginierung**. Jede Seite von `GET /scim/v2/Users` liefert in der Listenantwort eine Eigenschaft `nextCursor`; übergeben Sie sie als `?cursor=` zurück, um die nächste Seite abzurufen. Fehlt `nextCursor`, ist die Auflistung vollständig. Die Seitengröße wird über `count` gesteuert (Standard 100, maximal 200).

Bei einem client-bezogenen Token liefert ein `startIndex` größer als 1 am Users-Endpunkt einen `400`-Fehler mit dem Hinweis auf Cursor-Paginierung; Offset-Paginierung über die erste Seite hinaus wird nicht angeboten. `totalResults` wird **vollständig weggelassen**, solange `nextCursor` vorhanden ist, und enthält die exakte Gesamtzahl nur auf der letzten Seite. Es meldet bewusst nicht die Größe der zurückgegebenen Seite: Ein synchronisierender Client, der `totalResults` las, feststellte, dass es der Zahl der gerade erhaltenen Ressourcen entsprach, und daraus schloss, das gesamte Verzeichnis zu haben, las den Mandanten stillschweigend unvollständig. Steuern Sie die Schleife über `nextCursor`, niemals über `totalResults`, und behandeln Sie ein fehlendes `totalResults` als „noch nicht bekannt“, nicht als null.

**Auch Gruppenauflistungen sind cursorbasiert paginiert.** `GET /scim/v2/Groups` liefert sowohl in der gefilterten als auch in der
ungefilterten Form einen `nextCursor`; folgen Sie ihm auf dieselbe Weise. `startIndex` wird bei Groups für Clients, die es bereits verwenden,
weiterhin akzeptiert, aber in `ServiceProviderConfig` **nicht ausgewiesen**, und Sie sollten sich nicht darauf verlassen: `pagination.index` ist eine
Aussage über den Provider, nicht über eine einzelne Collection, und `/Users` unterstützt es nicht. Der einzige Wert, der überall zutrifft, ist
daher `false`. Verwenden Sie Cursor; sie funktionieren bei beiden.

Eine gefilterte Gruppenauflistung scannt in begrenzten Fenstern, statt den gesamten Mandanten zu materialisieren, und kann daher eine
leere Seite liefern, obwohl weiter hinten noch Treffer existieren. In diesem Fall liefert sie einen `nextCursor` und **lässt**
`totalResults` **weg**: Eine leere Seite mit Cursor bedeutet „weitermachen“, eine leere Seite ohne Cursor bedeutet, dass die
gefilterte Menge tatsächlich leer ist. Behandeln Sie die erste leere Seite nicht als Ende der Collection.

`count=0` liefert bei beiden Collections `totalResults` ohne Ressourcen (RFC 7644 §3.4.2.4), und ein negativer
`count` wird mit `400` abgelehnt statt begrenzt.

### Gruppenmitgliedschaft per PATCH {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` akzeptiert die Formen für Mitgliedschaftsänderungen, die die großen Identitätsprovider tatsächlich senden:

- **Mitglieder hinzufügen:** `op: "add"` mit `path: "members"` und einem Werte-Array aus `{ "value": "user-id" }`-Objekten. Duplikate werden ignoriert.
- **Mitglieder ersetzen:** `op: "replace"` mit `path: "members"` ersetzt die gesamte Mitgliedschaft durch das übergebene Array.
- **Ein bestimmtes Mitglied entfernen (Werte-Array):** `op: "remove"` mit `path: "members"` und einem Werte-Array der zu entfernenden Mitglieds-IDs (die Form, die Entra ID sendet).
- **Ein bestimmtes Mitglied entfernen (Pfadfilter):** `op: "remove"` mit `path: 'members[value eq "user-id"]'`, wobei die ID im Pfadfilter steht und kein Wert mitgegeben wird (die Form, die Okta zur Deprovisionierung sendet).
- **Alle Mitglieder entfernen:** `op: "remove"` mit `path: "members"` und ohne Wert leert die Gruppe.

Ein `members`-Wert, der kein Array ist, wird mit `400 invalidValue` abgelehnt.

Ein `PUT` oder `PATCH` auf eine Gruppe, die gelöscht wird, während die Anfrage angewendet wird, antwortet mit `404` und bringt die Gruppe nicht zurück.

### Zuordnung von Gruppen zu Rollen {#group-to-role-mapping}
Die Mitgliedschaft in einer SCIM-Gruppe kann Anwendungsrollen gewähren. Zuordnungen bestehen aus einer Zeile pro Paar (Gruppe, Rolle), und eine Gruppe kann mehrere Rollen gewähren. Sie werden bei der **Token-Ausstellung** aufgelöst: Die effektiven Rollen eines Benutzers sind seine direkt zugewiesenen Rollen plus die Rollen jeder zugeordneten Gruppe, der er angehört. Das Hinzufügen oder Entfernen eines Gruppenmitglieds wirkt sich also beim nächsten Token aus, ohne den Benutzerdatensatz anzufassen. Ein leerer Zuordnungsspeicher hat keine Wirkung.

Zuordnungen werden über `IScimGroupRoleMappingStore` gespeichert (implementiert von den Azure- und AWS-Speicherprovidern; andernfalls ist ein In-Memory-Standard registriert) und über die Administrationsoberfläche der hostenden Anwendung verwaltet, nicht über die SCIM-API selbst.

Optional erhält ein Client mit aktiviertem `IncludeGroupsInTokens` außerdem die Anzeigenamen der SCIM-Gruppen des Benutzers als Claim `groups` in den ausgestellten Tokens.

## Organisationsbezogenes SCIM {#organization-scoped-scim}

Ein organisationsbezogener Berechtigungsnachweis provisioniert eine einzige [Organisation](organizations). Seine Benutzer sind die Mitglieder dieser Organisation, und seine Gruppen gehören ihr. Wo sich die beiden Arten unterscheiden, beschreibt der Text an anderen Stellen dieser Seite ein client-bezogenes Token.

### Geltungsbereich {#scope}

| Berechtigungsnachweis | Wie er entsteht | Beschränkt auf |
|---|---|---|
| Ein Token der Bibliothek, das `organizationScoped` ist | `POST /api/v1/scim/tokens` | seine `organizationId` |
| Ein Token eines [externen Issuers](#external-issuers) | der Identitätsprovider signiert es | die Organisation, die seinen Mandanten hält |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationScoped` ohne `organizationId` ergibt `400 invalid_request`. Eine `organizationId`, die keine Organisation benennt, ergibt `400 unknown_organization`.
- Ein Token, das nur eine `organizationId` hat, ist **nicht** organisationsbezogen. Es [kennzeichnet](#tagging-a-connectors-users-with-an-organization), was es anlegt, und die Eigentümerschaft richtet sich weiterhin nach dem Client. Ein Token, das erzeugt wurde, bevor es `organizationScoped` gab, ist nicht organisationsbezogen.
- Jedes aufgelistete Token zeigt `organizationScoped`.
- Der Wert eines organisationsbezogenen Tokens beginnt mit `authagonal_org_`, und ein Knoten mit v0.32.0 oder älter beantwortet es mit `401`.

Beide Berechtigungsnachweise sehen dieselben Mitglieder und dieselben Gruppen ihrer Organisation und nichts von irgendeiner anderen. Ein client-bezogenes Token sieht nie ein Konto oder eine Gruppe, die ein organisationsbezogenes angelegt hat.

Ein organisationsbezogenes Token der Bibliothek hat weiterhin seine `clientId`, sodass dessen `allowedEmailDomains` und `Scim:Clients:{clientId}:AllowedEmailDomains` weiterhin `userName` und `email` begrenzen: Ein `POST` außerhalb davon ergibt `400`, und ein `PUT` oder `PATCH` verschiebt keine Adresse aus ihnen hinaus. Für das Token eines externen Issuers gibt es keine solche Begrenzung.

| Status | Wann |
|---|---|
| `401` | das Token ist unbekannt, widerrufen oder abgelaufen; sein Client fehlt oder ist deaktiviert; seine Organisation gibt es nicht mehr; ein externes Token besteht eine Prüfung nicht, oder keine Organisation hält seinen Mandanten |
| `403` | die Organisation ist deaktiviert |
| `429` | mehr als 200 Anfragen in einer Minute für eine Organisation, über alle ihre Berechtigungsnachweise hinweg |
| `503` | die Schlüssel des Issuers oder ein Store lassen sich nicht lesen; `Retry-After: 30` |

### Externe Issuer {#external-issuers}

Ein Identitätsprovider kann sein eigenes Access Token anstelle eines Tokens der Bibliothek senden. Führen Sie die Issuer, die Sie akzeptieren, unter `Scim:ExternalIssuers` auf. Dieses Beispiel akzeptiert die v1-Tokens von Microsoft Entra:

```json
{
  "Scim": {
    "ExternalIssuers": [
      {
        "Name": "entra-v1",
        "MetadataAddress": "https://login.microsoftonline.com/common/.well-known/openid-configuration",
        "Issuer": "https://sts.windows.net/{tenantid}/",
        "Audiences": ["api://your-scim-application-id"],
        "TenantClaim": "tid",
        "RequiredClaims": { "appid": "the-provisioning-application-id" },
        "AllowDelegatedTokens": false
      }
    ]
  }
}
```

Entnehmen Sie die Werte für `Audiences` und `appid` einem Token, das Ihr Verzeichnis sendet.

| Schlüssel | Bedeutung |
|---|---|
| `Name` | Erforderlich, eindeutig ohne Beachtung der Groß- und Kleinschreibung. Die Einstellungen einer Organisation benennen den Issuer damit. |
| `MetadataAddress` | Erforderlich. Die `https`-Adresse des OpenID-Metadatendokuments, das die Signaturschlüssel benennt. |
| `Issuer` | Erforderlich. Das erwartete `iss`, mit `{tenantid}` genau einmal. |
| `Audiences` | Mindestens eine. Das Token muss eine davon enthalten. |
| `TenantClaim` | Der Claim, der die Mandanten-ID enthält. Standard `tid`. |
| `RequiredClaims` | Claims, die das Token enthalten muss, jeder mit dem einen zulässigen Wert. |
| `AllowDelegatedTokens` | Standard `false`: Ein Token, das für eine angemeldete Person ausgestellt wurde, ein Zugriffstoken oder ein ID-Token, wird abgelehnt. |

Der Host startet nicht mit einem unvollständigen Eintrag oder mit einem falsch geschriebenen Schlüssel unter `Scim:ExternalIssuers`.

Ein Token wird akzeptiert, wenn all dies zutrifft:

- es ist mit einem der Schlüssel des Issuers und `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES256`, `ES384` oder `ES512` signiert;
- es hat ein `exp`, ist zeitlich gültig und enthält eine der `Audiences`;
- `iss` ist gleich `Issuer`, wobei der Mandanten-Claim des Tokens selbst an der Stelle von `{tenantid}` steht;
- sofern `AllowDelegatedTokens` nicht aktiviert ist, hat es kein `scp` und zeigt, dass es das eigene Token einer Anwendung ist: Es hat kein `nonce`, und entweder gibt es `idtyp: app` an, oder es nennt einen Client (`appid`, `azp` oder `client_id`) und sein `sub` fehlt, ist dieser Client oder gleicht seinem `oid`, wobei das Token dann keinen `scope`-Claim haben darf. Passen die Anwendungstoken eines Anbieters zu keinem von beiden, aktivieren Sie `AllowDelegatedTokens` zusammen mit `RequiredClaims`, die nur das Token der Anwendung trägt;
- jeder Claim in `RequiredClaims` passt.

Setzen Sie `RequiredClaims`. Ohne diese Angabe wird jede Anwendung akzeptiert, die ein solches Token für einen Mandanten erhalten kann, den eine Organisation hält.

Signaturschlüssel werden für `Cache:OidcDiscoveryCacheMinutes` zwischengespeichert. Eine unbekannte Schlüssel-ID ruft sie erneut ab, höchstens einmal in 30 Sekunden. Lassen sie sich nicht abrufen, werden die zwischengespeicherten Schlüssel noch bis zu 24 Stunden verwendet.

### Einstellungen der Organisation {#organization-settings}

Eine Organisation legt unter `/api/v1/organizations/{id}/scim` fest, welche Mandanten ihre eigenen sind und wie die Namen ihres Verzeichnisses auf Rollen abgebildet werden (die [Admin-API](admin-api#scim-settings) nennt die Routen und Fehlercodes):

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Ein Mandant eines Issuers gehört zu einer einzigen Organisation. Eine Änderung gilt ab der nächsten SCIM-Anfrage auf jeder Instanz.

### Mitglieder {#members}

- `GET /scim/v2/Users` listet jedes Mitglied der Organisation auf, wie auch immer es beigetreten ist. `active` ist `true`, wenn die Mitgliedschaft `active` und das Konto nicht geschlossen ist.
- Die Mitgliedschaft hält in `scim` fest, wie das Verzeichnis die Person nennt: `userName`, `externalId` und `createdAccount` (SCIM hat das Konto angelegt; ein Verzeichnis, das die Person löscht und neu anlegt, behält es). Die [Mitglieder-API](admin-api#list-members) zeigt dies an. `userName` in SCIM ist dieser Wert, andernfalls die E-Mail-Adresse des Kontos. `refusedUserName` ist ein Name, den das Verzeichnis gesendet hat und der nicht übernommen wurde ([Personen ändern](#changing-people)). Sobald eine Anfrage die `roles` der Person geändert hat, hält `roleNames` die vom Verzeichnis zugewiesenen Namen fest: Wird einer entfernt, entfällt nur, was kein anderer zugewiesener Name gibt.
- `userName eq` passt auf diesen Wert, dann auf die E-Mail-Adresse, dann auf einen `userName`, den sich die Mitgliedschaft als abgelehnt gemerkt hat (`scim.refusedUserName`, siehe [Personen ändern](#changing-people)), ohne Beachtung der Groß- und Kleinschreibung. `externalId eq` passt genau auf diesen Wert.
- `startIndex` und `count` funktionieren (Standard 100, maximal 200; `count=0` liefert nur die Gesamtzahl), ebenso `cursor`. `totalResults` ist immer die Gesamtzahl.

### Personen hinzufügen {#adding-people}

`POST /scim/v2/Users` antwortet mit `201`, wenn es ein Konto anlegt, ein bestehendes hinzufügt oder ein Mitglied verknüpft, das das Verzeichnis noch nicht benannt hat.

- `userName` ist erforderlich. Seine Domain muss eine [verifizierte Domain](organizations#verified-domains-and-automatic-membership) dieser Organisation sein oder eine Subdomain, die keine andere Organisation verifiziert hat. Andernfalls: `400 invalidValue`. Eine Domain, deren Anspruch [verfallen](organizations#re-checking-a-verified-domain) ist, lässt niemanden neu zu, auch nicht an einer Subdomain, die nicht eigens verifiziert ist: Für einen Benutzer, der noch kein aktives oder gesperrtes Mitglied der Organisation ist, gilt auch dann `400 invalidValue`, während ein Mitglied, das das Verzeichnis noch nicht benannt hat, verknüpft wird. Eine Adresse in der Domain wird weder bestätigt noch ist sie ein Grund, ein Konto von anderswo aufzunehmen.
- Die E-Mail-Adresse des Kontos ist die primäre E-Mail-Adresse, andernfalls die geschäftliche, andernfalls `userName`. Die Domain-Regel für `userName` oben gilt nicht für diese Adresse: Ein neues Konto kann eine Adresse außerhalb der verifizierten Domains der Organisation oder in einer verfallenen Domain haben.
- Ein bestehendes Konto mit dieser E-Mail-Adresse tritt bei. Es ergibt `409 uniqueness`, wenn das Konto kein Mitglied ist, seine E-Mail-Adresse nicht in der Domain dieser Organisation liegt und es nicht für diese Organisation angelegt wurde. Wer vom Verzeichnis verknüpft war, als ein Administrator ihn entfernt hat, kann erneut hinzugefügt werden.
- Ein bestehendes Konto, dessen E-Mail-Adresse nie bestätigt wurde, verliert unmittelbar bevor das Verzeichnis dieser Organisation es zum ersten Mal verknüpft alles, womit man sich bisher darin anmelden konnte: Passwort, zweite Faktoren, externe Logins, Sitzungen und Grants. Sendet eine auf diese Weise entfernte Unternehmensanmeldung eine andere Adresse als die des Kontos, findet die nächste Anmeldung der Person darüber weder das Login noch das Konto und legt ein zweites Konto an (bei ausgeschalteten Just-in-Time-Konten wird sie mit `access_denied` abgelehnt). Der Weg zurück ist, [die Kennung](admin-api#link-external-identity) mit dem ersten Konto zu verknüpfen (`POST /api/v1/profile/{userId}/identities`, mit `provider` und `providerKey`, die das zweite Konto in `externalLogins` aufführt). Das Konto vermerkt, dass es [übernommen](self-service-sso#adopting-an-account-that-never-confirmed-its-email) wurde. Eine auf diese Weise übernommene Person zu löschen und erneut anzulegen entfernt daher nichts, ebenso wenig das erneute Hinzufügen einer Person, die ein Administrator entfernt hat, während das Verzeichnis sie verknüpft hatte. Ein von einer früheren Version verknüpftes Konto trägt keinen solchen Vermerk: Hat auch die Organisation keinen (das `DELETE` hat die Mitgliedschaft gelöscht, oder ein Administrator hat die Person vor dieser Version entfernt oder hinzugefügt), gilt das nächste Anlegen als das erste. Ein Anlegen, das die Apps ablehnen, ändert nichts. Für eine Person, die in diese Organisation eingeladen wurde und noch nicht angenommen hat, bleibt der Einladungslink gültig, es sei denn, das Konto hat außerdem ein unbenutztes Token zum Passwortwechsel, das eine Anmeldung ausgegeben hat: Dieses wird entfernt und der Link mit ihm, die Einladung muss dann erneut gesendet werden.
- Ein bereits verknüpftes Mitglied ergibt `409`. Ebenso ein `userName` oder eine `externalId`, die ein anderes Mitglied dieser Organisation hat. Eine Ausnahme ist ein `PUT` oder `PATCH`, das die Person abschaltet, siehe weiter unten.
- Bei einem neuen Konto ist `organizationId` auf die Organisation gesetzt, außer wenn seine E-Mail-Adresse in der verifizierten Domain einer anderen Organisation liegt. Seine E-Mail-Adresse gilt nur dann als bestätigt, wenn sie in der Domain der Organisation liegt oder eine Provisionierungs-App mit `emailVerified` antwortet.
- Bei einem Konto auf der Domain einer anderen Organisation ändert dieses Verzeichnis nie Namen oder E-Mail-Adresse, und es kann kein Konto auf eine solche Adresse verschieben. Wird eine solche Person gelöscht, ergibt erneutes Hinzufügen `409`.
- Ein weggelassenes `active` bedeutet `true` für jemanden, der hinzugefügt wird. Es akzeptiert einen booleschen Wert oder die Zeichenketten `"True"` und `"False"`.

### Personen ändern {#changing-people}

`PUT` und `PATCH` auf jemanden, der kein Mitglied ist, ergeben `404`.

- `active: false` sperrt die Mitgliedschaft; `active: true` macht sie `active`.
- `active: true` per `PUT` oder `PATCH` für jemanden, der noch kein aktives oder gesperrtes Mitglied ist, prüft, was der `POST` prüft, und zwar für die aktuelle Adresse des Kontos, für jeden `userName`, den die Mitgliedschaft führt (auch einen abgelehnten), und für den, den die Anfrage angibt: Jeder muss in einer Domain liegen, die diese Organisation verifiziert hat (die spezifischste verifizierte Domain entscheidet, eine von einer anderen Organisation verifizierte Subdomain gehört also nicht dieser), die die eigenen Domains des Tokens zulassen und deren Anspruch nicht [verfallen](organizations#re-checking-a-verified-domain) ist. Andernfalls `400 invalidValue`, wie beim `POST`. Das betrifft eingeladene Personen, die noch nicht angenommen haben, und solche, die ein Beitritt, der niemanden aufgenommen hat, gesperrt zurückgelassen hat. Wird eine solche Person ausgeschaltet, während eine dieser Prüfungen sie abweist, bleibt sie eine, die nie aufgenommen wurde, und ein späterer `POST`, der `active` nicht nennt, lässt sie ausgeschaltet. Daran ändert es nichts, sie danach zu verknüpfen, per `PUT` oder per `PATCH` von `externalId` oder `userName`, und ebenso wenig, wenn erneut mitgeteilt wird, dass sie ausgeschaltet ist. Wer also an eine Adresse außerhalb der Domains dieser Organisation eingeladen und seither vom Verzeichnis verknüpft wurde, wird von diesem nicht eingeschaltet: `active: true` per `PUT` oder `PATCH` ergibt `400`, ein `POST` `409`. Die Person wird aktiv, indem sie die Einladung annimmt oder ein Administrator sie aktiv setzt. Hat das Verzeichnis sie ausgeschaltet, lässt sich die Einladung nicht mehr annehmen, und nur ein Administrator schaltet sie ein. Ein `DELETE` entfernt die Mitgliedschaft: Danach macht das Annehmen der Einladung die Person nicht mehr zum Mitglied, ein `POST` ergibt weiterhin `409`, und ein Administrator muss sie erneut hinzufügen. Wer ausgeschaltet wurde und Mitglied ist (darunter jemand, den das Verzeichnis angelegt oder eingeladen und ausgeschaltet hat, während diese Prüfungen erfüllt waren), ist weiterhin Mitglied: `active: true` schaltet ihn ohne diese Prüfungen wieder ein, auch wenn seine Domain inzwischen verfallen ist. Das ist beabsichtigt: Ein Mitglied wieder einzuschalten ist keine neue Aufnahme. Eine Adressänderung innerhalb einer verfallenen Domain lässt die neue Adresse unbestätigt, auch bei einem Mitglied: siehe [erneute Prüfung einer verifizierten Domain](organizations#re-checking-a-verified-domain).
- `PUT` löscht den Namen, die Sprache und die `externalId`, die es weglässt; `PATCH` behält sie. Keines von beiden löscht `userName`, und Rollen ändern sich nur, wenn `roles` gesendet wird.
- `PATCH` akzeptiert `add` und `replace` mit oder ohne `path`, `remove` nur mit `path`, und gefilterte Pfade wie `emails[type eq "work"].value`. `userName` oder `active` zu entfernen oder `id`, `meta` oder `groups` zu schreiben, ergibt `400 mutability`.
- Die E-Mail-Adresse folgt einem neuen `userName` nur dort, wo der alte `userName` die E-Mail-Adresse war. Wird die Adresse dann nicht verschoben (die Person hat eine Einladung nicht angenommen, der Anspruch auf eine Domain ist verfallen, eine andere der folgenden Regeln oder die Domains des Tokens lehnen sie ab), wird auch dieser `userName` nicht gespeichert: Die Antwort zeigt den früheren, und dieselbe Anfrage verschiebt die Adresse, sobald der Ablehnungsgrund entfallen ist. Die Mitgliedschaft merkt sich den abgelehnten Namen als `scim.refusedUserName`, sodass ein Verzeichnis, das keine `externalId` führt, die Person trotzdem findet: `userName eq` passt darauf ebenso wie auf den früheren, und ein `POST` mit diesem Namen oder die Änderung eines anderen Mitglieds auf ihn antwortet mit `409`. Ein Name, der die Adresse eines anderen Kontos ist, wird nicht gemerkt, und einer, der später zur Adresse eines Kontos wird, passt nicht mehr: Er gehört dieser Person, und ein `POST` dafür legt sie an. Er wird verworfen, sobald der Name übernommen wird oder das Verzeichnis einen anderen sendet. Gibt die Anfrage einen neuen `userName` zusammen mit einem anderen neuen `emails`-Wert an, wird der `userName` wie gesendet gespeichert, obwohl die Adresse bleibt, und dieselbe Anfrage, nach Wegfall des Ablehnungsgrunds gesendet, verschiebt die Adresse auf den `emails`-Wert. Eine Adresse, die verschoben wird, muss [nachgewiesen](#a-change-of-address) werden.
- Ein `userName`, eine `externalId` oder eine E-Mail-Adresse, die jemand anderes hat, ergibt `409`. Ausgenommen ist ein `PUT` oder `PATCH` mit `active: false`: Ein `userName` oder eine `externalId`, die ein anderes Mitglied hat, bleibt wie bisher, ebenso eine E-Mail-Adresse, die ein anderes Konto hat oder die ungültig ist (kein `400 invalidValue`), der Rest der Anfrage wird angewendet, und die Antwort zeigt die gespeicherten Werte.
- `active: true` für jemanden, dessen Anlegen nie abgeschlossen wurde, wird wie ein Anlegen mit `400 invalidValue` abgelehnt, solange der Anspruch auf seine Domain [verfallen](organizations#re-checking-a-verified-domain) ist.
- Die Adresse einer Person mit einer offenen Einladung, von dieser Organisation oder einer anderen, wird nicht verschoben. Eine Anfrage, die sie verschieben würde, schreibt weder Name noch Sprache noch E-Mail, und die Antwort zeigt, was gespeichert ist. Ein Verzeichnis beendet nie eine Einladung: Die Person zu aktivieren oder zu deaktivieren, sie zu entfernen und erneut anzulegen lässt die Einladung offen ([Einladungen](organizations#invitations) sagt, was sie beendet).

Ein Konto kann mehreren Organisationen angehören. Diese Organisation darf **Namen, Sprache und E-Mail-Adresse** nur dann schreiben, wenn die E-Mail-Adresse des Kontos und die neue in ihrer verifizierten Domain liegen oder wenn SCIM das Konto für sie angelegt hat, keine der beiden Adressen in der verifizierten Domain einer anderen Organisation liegt und keine andere Organisation die Person führt. Andernfalls werden diese Änderungen angenommen und nicht angewendet, und die Antwort zeigt, was das Konto enthält. `active`, `roles`, `userName` und `externalId` gelten weiterhin. Solange der Anspruch auf die Domain der jetzigen E-Mail-Adresse des Kontos [verfallen](organizations#re-checking-a-verified-domain) ist, verschiebt die Domain allein keine Adresse: Eine neue E-Mail-Adresse wird nur geschrieben, wenn SCIM das Konto für diese Organisation angelegt hat.

Die Bibliothek speichert aus SCIM keine Enterprise-Attribute, Adressen, Telefonnummern und kein Foto. Diese und andere Attribute, die sie nicht speichert, werden angenommen und ignoriert.

### Konten und `active` {#accounts-and-active}

`Scim:DeactivateAccounts` (Standard `false`) legt fest, ob ein Verzeichnis auch Konten schließt:

| Anfrage | Aus | Ein, für ein Konto, das die Organisation verwaltet |
|---|---|---|
| `active: false` | sperrt die Mitgliedschaft | schließt auch das Konto |
| `DELETE` | entfernt die Mitgliedschaft | schließt auch das Konto |
| `active: true` oder ein `POST`, das die Person hinzufügt | macht die Mitgliedschaft `active` | öffnet auch ein geschlossenes Konto |

Ein geschlossenes Konto kann sich nicht anmelden, und seine Sitzungen und Grants werden widerrufen. **Ein geschlossenes Konto sperrt die Person in jeder Organisation aus.** Das Konto wird nie gelöscht.

Die **E-Mail-Adresse** des Kontos, nicht sein `userName`, entscheidet, ob die Organisation es verwaltet:

- in der verifizierten Domain dieser Organisation: verwaltet;
- in der verifizierten Domain einer anderen Organisation: nicht verwaltet, unabhängig vom `userName`;
- in keiner verifizierten Domain: nur verwaltet, wenn das Konto für diese Organisation angelegt wurde (`createdAccount` oder die `organizationId` des Kontos). Ein Host, der Personen importiert, muss eines von beiden setzen.

Solange der Anspruch auf die Domain [verfallen](organizations#re-checking-a-verified-domain) ist, wird ein Konto nicht verwaltet, das eine von niemandem angenommene Einladung in diese Organisation hält und nicht für sie angelegt wurde: Es kann dem neuen Inhaber der Domain gehören.

Bei einem Konto, das die Organisation nicht verwaltet, ändern `active` und `DELETE` nur die Mitgliedschaft, und keines von beiden öffnet ein geschlossenes Konto. Ein geschlossenes Konto, das sie verwaltet, öffnet sie, wer auch immer es geschlossen hat. Das erneute Abschalten der Einstellung öffnet niemanden. Client-bezogene Tokens sind davon nicht betroffen.

`DELETE` entfernt die Person außerdem aus den Gruppen der Organisation, antwortet mit `204` und ergibt bei Wiederholung `404`. Wie beim Entfernen über die API wird außerdem die `organizationId` des Kontos geleert, wenn sie diese Organisation benennt und die E-Mail-Adresse des Kontos in einer verifizierten Domain der Organisation liegt. Andernfalls bleibt der Wert erhalten, damit das Verzeichnis dieselbe Person wieder hinzufügen kann. Wo dieser Wert, oder bei einer E-Mail-Adresse in der Domain `AllowAutoMembership`, die Person trotzdem hineinbrächte, wird die Mitgliedschaft nicht gelöscht, sondern als [`removed`](organizations#granting-membership) behalten: Kein Token nennt für sie die Organisation, SCIM und die Mitglieder-API zeigen sie nicht an, und eine Anmeldung fügt sie nicht wieder hinzu. (Eine Organisation mit ausgeschaltetem `RequireMembershipForTokens` wird in einer Anfrage, die nach ihr fragt, weiterhin genannt.) In allen anderen Fällen wird die Mitgliedschaft gelöscht, und die Person ist wieder Mitglied, wenn `AllowAutoMembership` später eingeschaltet wird oder sie sich über die eigene SSO-Verbindung der Organisation anmeldet. `DELETE` ruft keine Provisionierungs-App auf: Eine App erfährt davon durch das [Ereignis](organizations#organization-events) `organization.member.removed`.

### Platzprüfung {#seat-check}

Wenn `active` jemanden einschaltet (ein neues Mitglied, ein eingeladenes oder gesperrtes, oder ein geschlossenes Konto, das geöffnet wird), wird zuvor jede Provisionierungs-App gefragt: [Zulassung zur Organisation](provisioning#organization-admission). Eine Ablehnung ergibt `400 invalidValue` mit dem Grund der App. Jeder andere Fehlschlag ergibt `503`, und die Anfrage kann erneut gesendet werden.

### Rollen {#roles}

Organisationsbezogene Benutzer haben `roles`. Eine Rollenzuordnung macht aus den Namen des Verzeichnisses [Organisationsrollen](organizations#organization-scoped-roles). Der Host setzt einen Standard für alle Organisationen:

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- Die eigene `roleMap` einer Organisation ersetzt `Scim:RoleMap` vollständig. Ihr `defaultRole` hat Vorrang vor `Scim:DefaultRole`, und `Member` wird verwendet, wenn keines von beiden gesetzt ist. Namen werden ohne Beachtung der Groß- und Kleinschreibung verglichen. Die Bibliothek liefert keine Zuordnung mit.
- Das Verzeichnis verwaltet nur die Rollen, die die Zuordnung nennt, und die Standardrolle. Jede andere Rolle, etwa `AccountOwner`, wird nie hinzugefügt oder entfernt.
- Ein Wert, den die Zuordnung nicht nennt, wird ignoriert und protokolliert. Ein Mitglied, dem keine verwaltete Rolle bleibt, erhält die Standardrolle.
- `roles` in einer Antwort führt die Namen der Zuordnung für die Rollen auf, die die Person hat. Der erste ist als `primary` gekennzeichnet.
- Ein `remove` per Filter akzeptiert `roles[value eq "…"]` oder `roles[primary eq "…"]`. Jeder andere Filter ergibt `400 invalidFilter`.

### Gruppen {#groups}

- Die Gruppen gehören der Organisation. Alle ihre organisationsbezogenen Berechtigungsnachweise sehen dieselben; jede andere Gruppe ergibt `404`.
- Jedes Mitglied einer Gruppe muss Mitglied der Organisation sein. `POST` und `PUT` werden als Ganzes mit `400 invalidValue` abgelehnt, wobei jedes abgelehnte Mitglied genannt wird. `PATCH` wendet die übrigen an und antwortet dann mit `400`.
- `externalId` ist innerhalb der Organisation eindeutig. `Auth:MaxScimGroupsPerClient` ist die Höchstzahl an Gruppen, die eine Organisation haben darf (`403`), und `Auth:MaxScimGroupMembers` gilt.
- `groupRoles` in den Einstellungen der Organisation ordnet dem `displayName` einer Gruppe, ohne Beachtung der Groß- und Kleinschreibung, Rollen zu. Sie zählen wie die übrigen Rollen des Mitglieds und werden getrennt von ihnen geführt: siehe [Organisationsbezogene Rollen](organizations#organization-scoped-roles). SCIM `roles` zeigt sie nicht an.
- Die mandantenweite [Zuordnung von Gruppen zu Rollen](#group-to-role-mapping) liest nie die Gruppen einer Organisation.
- Der Claim `groups` führt die Gruppen einer Organisation nur in einem Token auf, das für diese Organisation an ein `active`-Mitglied ausgestellt wird.
- Apps mit `ReceiveGroups` werden zu jeder Änderung gefragt: [Gruppen-Callbacks](provisioning#group-callbacks).
- `503` bedeutet, dass eine App oder ein Store ausgefallen ist. Senden Sie die Anfrage erneut.

### Audit und Ereignisse {#audit-and-events}

Der Audit-Akteur ist `scim:{clientId}/token/{tokenId}` für ein Token der Bibliothek und `scim:organization:{orgId}` für ein externes. Die Aktionen sind `scim.organization_member_added`, `scim.organization_member_linked`, `scim.user_created`, `scim.user_replaced`, `scim.user_patched`, `scim.user_deleted`, `scim.group_created`, `scim.group_replaced`, `scim.group_patched` und `scim.group_deleted`, jeweils mit der ID der Organisation.

`IAuthHook` erfährt von einem neuen und von einem geänderten Konto, nie von einer Löschung. Änderungen der Mitgliedschaft lösen die [Organisationsereignisse](organizations#organization-events) aus. Eine Änderung nur an `userName` oder `externalId` löst keines aus, ebenso wenig eine abgelehnte Anfrage.

## Ein Wechsel der Adresse {#a-change-of-address}

Ein Verzeichnis sendet dieselbe Anfrage, wenn es eine Person umbenennt und wenn es ein Konto an jemand anderen übergibt. Sobald ein SCIM-`PUT` oder -`PATCH` einem Konto eine andere E-Mail-Adresse gibt, öffnet es deshalb nichts von dem mehr, was das Konto vorher hatte, bis die neue Adresse nachgewiesen ist. Das gilt für ein clientbezogenes Token und für das Verzeichnis einer Organisation, wo es [die Adresse schreiben darf](#changing-people).

Ein Wechsel der Groß- und Kleinschreibung ist kein Wechsel der Adresse. Ein Konto, das zurückverschoben wird, während die neue Adresse noch nicht nachgewiesen ist, und zwar auf die Adresse, für die es zuletzt nachgewiesen war, öffnet sich wie zuvor. Beendete Sitzungen bleiben beendet.

Sendet das Verzeichnis eines clientbezogenen Tokens in getrennten `PATCH`-Anfragen eine Adresse in `userName` und eine andere in `emails`, ändert sich die Adresse des Kontos jedes Mal, und jede Änderung meldet die Person ab.

### Bis die Adresse nachgewiesen ist {#until-the-address-is-proven}

- Die Person wird abgemeldet. Refresh Tokens, Autorisierungscodes, Gerätecodes und bereits verschickte Links funktionieren nicht mehr. `/connect/authorize`, die Gerätezulassung, das Erteilen einer Zustimmung, das Beantworten einer Genehmigungsanfrage und das Ändern zweiter Faktoren weisen eine frühere Sitzung sofort ab. Anderswo gilt sie bis zu ihrer nächsten Security-Stamp-Prüfung (`Auth:SecurityStampRevalidationMinutes`, standardmäßig 30), und bis dahin kann sie noch die Sitzung und die Anwendungsliste lesen (`GET /api/auth/session`, `GET /api/auth/apps`), das Profil lesen und ändern, Zustimmungen und Grants auflisten und beenden, Genehmigungsanfragen auflisten, einen Gerätecode nachschlagen und ablehnen, sich abmelden und, mit [serverseitigen Sitzungen](auth-api#sessions-self-service), die Sitzungen des Kontos auflisten und beenden, auch seit dem Wechsel begonnene, samt deren Refresh Tokens.
- `/connect/userinfo` lehnt ein früheres Access Token mit `401` ab, ein Token Exchange lehnt eines als `subject_token` mit `invalid_grant` ab, und die [Introspection](auth-api#token-introspection-rfc-7662) antwortet mit `active: false`. Als `actor_token`, bei dem nur geprüft wird, ob es ein gültiges Token des aufrufenden Clients ist, wird ein früheres Token angenommen und ändert nichts am Ergebnis. Eine API, die Access Tokens selbst prüft, nimmt eines an, bis es abläuft.
- Die Introspection antwortet für jedes Token des Kontos mit `active: false`, bis die Adresse nachgewiesen ist, auch für eines, das ein Administrator seit dem Wechsel ausgestellt hat.
- Der Nachweis bringt nichts zurück. Ein Access Token oder ein Refresh Token von davor bleibt abgelehnt, und ebenso, was aus einer Anmeldung oder Gerätezulassung eingelöst wird, die beim Wechsel der Adresse gerade lief.
- Das richtige Passwort oder ein Passkey wird mit `403 address_changed` beantwortet. Ein falsches Passwort wird wie bisher beantwortet.
- Eine Unternehmensanmeldung, die das Konto schon hat, wird mit [`error=address_changed`](auth-api#sign-in-rule-refusals) zurückgegeben, wo sie die Adresse nicht nachweist.
- Wo das Zurücksetzen des Passworts [kein Weg hinein](#how-the-person-gets-back-in) ist, lautet der Code einer Unternehmensanmeldung stattdessen `address_changed_contact_admin`, ebenso bei einem Passkey unter einer Anmelderegel, die das Passwort ausschließt und Passkeys noch erlaubt. Ein Passwort dort und ein Passkey auf einer gerouteten Domain oder unter einer Regel, die Passkeys ausschließt, werden wie bei jedem Konto beantwortet; unter einer Regel, die nur eine Unternehmensanmeldung erlaubt, ist das `403 sign_in_method_not_allowed`. Die Login-App zeigt den neuen Code ohne Link zum Zurücksetzen an.
- `EmailConfirmed` und `email_verified` sagen nicht, ob die Adresse nachgewiesen ist. Eine Änderung durch ein clientbezogenes Token lässt sie, wie sie waren. Das Verzeichnis einer Organisation bestätigt die neue Adresse nur, wo sie in der verifizierten Domain der Organisation liegt und dieser Anspruch nicht [verfallen](organizations#re-checking-a-verified-domain) ist.

### Wie die Person wieder hineinkommt {#how-the-person-gets-back-in}

Eine Unternehmensanmeldung, die das Konto schon hat, und die Bestätigung durch einen Administrator behalten die Anmeldemethoden des Kontos und widerrufen seine Grants noch einmal; an die neue Adresse geschickte Passwort-Links bleiben erhalten.

**Mit einer Unternehmensanmeldung, die das Konto schon hat.** Eine Anmeldung darüber öffnet das Konto, das sein Passwort, seine Passkeys, zweiten Faktoren und Unternehmensanmeldungen behält. Der Anbieter muss die neue Adresse senden und darf nicht `email_verified: false` melden. Die Domain darf nicht an eine andere Verbindung geleitet werden. Und die Verbindung muss entweder das Konto anhand dieser Adresse [übernehmen](self-service-sso#domains-an-organization-has-verified) können, oder ihr muss für die Adresse vertraut werden: Sie gehört zu der Organisation, die die Domain verifiziert hat, mit einem nicht verfallenen Anspruch, oder sie gehört zu keiner Organisation und führt entweder die Domain in `AllowedDomains` auf, oder keine Organisation hat die Domain verifiziert. Wo der Anbieter die Menschen an ihrer Adresse erkennt, bleibt die alte Adresse auch danach als Anmeldung auf dem Konto: [Entfernen Sie sie](#what-an-administrator-can-do), bevor diese Adresse an eine neue Person geht.

Bei einer Verbindung ohne Organisation und ohne `AllowedDomains` ist dieser Nachweis auf einer Domain, die keine Organisation verifiziert hat, allein das Wort des Anbieters, auch wo der Anbieter nicht angibt, ob die Adresse verifiziert ist. Wo ein Anbieter die Menschen ihre eigene Adresse ändern lässt, geben Sie der Verbindung `AllowedDomains`, womit jede andere Domain abgewiesen wird, oder verifizieren Sie die Domain, womit eine Verbindung dort keine Adresse mehr nachweisen kann, es sei denn, sie gehört zu dieser Organisation oder führt die Domain auf. Keines von beidem hindert eine Person daran, auf einer Domain, für die der Verbindung vertraut wird, die Adresse eines Kollegen zu wählen; der Anbieter muss deshalb einer sein, bei dem nur ein Administrator die Adresse ändern kann.

**Mit dem Zurücksetzen des Passworts.** [Passwort vergessen](auth-api#forgot-password) schickt einen Link an die neue Adresse, auch für ein Konto ohne Passwort. Das Zurücksetzen ist kein Weg hinein, wo die Domain der neuen Adresse an eine Verbindung geleitet wird oder eine [Anmelderegel](organizations#sign-in-rules) das Passwort ausschließt: Dort kann man sich nicht mit einem Passwort anmelden, und nichts wird gesendet. Das Zurücksetzen entfernt zuerst das frühere Passwort, zweite Faktoren, Passkeys und Unternehmensanmeldungen; die Person richtet sie also neu ein.

**Als jemand Neues.** Das Zurücksetzen des Passworts, eine erste Anmeldung über eine Unternehmensanmeldung, die das Konto nicht hatte, und ein [durch Registrierung beanspruchtes](user-upgrade) Konto zählen alle als jemand Neues: Was das Konto vorher hatte, wird entfernt, und dann öffnet es sich. Wo das Zurücksetzen kein Weg hinein ist, kann das Konto auch nicht durch Registrierung beansprucht werden. Ein Anbieter, der eine Person an ihrer Adresse erkennt (eine SAML-NameID im Format `emailAddress` oder ein `sub`, das die Adresse ist), sendet nach einem Wechsel der Adresse eine neue Anmeldung; das ist also der Weg seiner Benutzer. Darf die Verbindung das Konto nicht übernehmen, wird diese Anmeldung mit `access_denied` abgelehnt.

Eine Unternehmensanmeldung bringt die Person nicht hinein, wo:

- der Anbieter eine andere Adresse als die des Kontos sendet: noch die alte oder einen Alias, den er immer sendet. Bestätigen Sie die Adresse als Administrator, bevor das Passwort zurückgesetzt wird, denn das Zurücksetzen würde auch die Unternehmensanmeldung entfernen. Auf einer an eine Verbindung geleiteten Domain ist die Bestätigung dann der einzige Weg zurück hinein. Die Bestätigung hilft nicht, wo diese Unternehmensanmeldung nicht am Konto hängt: Die Person hat sie nie benutzt, oder sie wurde durch einen Administrator, eine Passwortzurücksetzung oder eine erneut gesendete Einladung entfernt. Legt die Verbindung Konten an (`JitProvisioningEnabled`), erzeugt die Anmeldung der Person dann ein zweites, leeres Konto. Spätere Anmeldungen mit derselben Kennung öffnen ebenfalls dieses zweite Konto, auch wenn sie die neue Adresse senden. Legt die Verbindung keine Konten an, wird die Anmeldung mit `access_denied` abgelehnt. Damit die Anmeldung das erste Konto öffnet, verknüpfen Sie sie mit diesem Konto (`POST /api/v1/profile/{userId}/identities`): siehe unten **Ein zweites Konto zusammenführen**.
- die `AllowedDomains` der Verbindung die neue Domain nicht aufführen. Bis dahin wird die Anmeldung mit `access_denied` abgelehnt, und die Adresse zu bestätigen ändert daran nichts.
- die Person auch zu einer anderen Organisation gehört und die Organisation der Verbindung die neue Domain nicht verifiziert hat oder dieser Anspruch verfallen ist. Bestätigen Sie die Adresse, oder lassen Sie die Person ihr Passwort zurücksetzen, wo das Zurücksetzen ein Weg hinein ist.
- der Anbieter die Person an ihrer Adresse erkennt und die Verbindung das Konto nicht übernehmen darf. Die neue Kennung ist eine neue Anmeldung; die Bestätigung allein hilft also nicht, und nach der Bestätigung wird einem Konto ohne Passwort auch kein Link zum Zurücksetzen mehr geschickt. Setzen Sie zuerst das Passwort zurück, wo das ein Weg hinein ist, oder [verknüpfen Sie die neue Kennung](admin-api#link-external-identity) (`POST /api/v1/profile/{userId}/identities`).

### Was ein Administrator tun kann {#what-an-administrator-can-do}

**Die Adresse bestätigen**, wo das Konto noch derselben Person gehört. Senden Sie `PUT /api/v1/profile` mit `emailConfirmed: true` und der neuen Adresse des Kontos als `email`, auch wo das Konto schon als bestätigt gilt. Ohne `email` oder mit einer anderen Adresse lautet die Antwort `409 confirmed_email_required`, und nichts ändert sich; ein Formular, das `emailConfirmed: true` bei jedem Speichern zurücksendet, bestätigt also keine Adresse, die niemand angesehen hat. `POST /api/v1/profile/confirm-email` tut dasselbe mit dem Token einer Bestätigungsmail.

Wo der Anbieter die Menschen an ihrer Adresse erkennt, bleibt die alte Adresse als Anmeldung auf dem Konto. Bevor diese Adresse an eine neue Person geht, [entfernen Sie die Anmeldung](admin-api#unlink-external-identity) (`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`), sonst öffnet die Unternehmensanmeldung dieser Person dieses Konto.

**[Die Einladung erneut senden](admin-api#resend-invite)**, um das Konto von vorn zu beginnen: Was es hatte, wird entfernt, und ein Link wird an die neue Adresse geschickt. Wo das Zurücksetzen [kein Weg hinein](#how-the-person-gets-back-in) ist, wird es mit `409 address_confirmation_required` abgelehnt, und nichts wird entfernt: Der Link würde ein Passwort setzen, mit dem man sich nirgends anmelden kann. Bestätigen Sie stattdessen die Adresse.

**Ein zweites Konto zusammenführen**, wo eine Unternehmensanmeldung für dieselbe Person ein weiteres angelegt hat: [Verknüpfen Sie die Kennung](admin-api#link-external-identity) mit dem ersten Konto (`POST /api/v1/profile/{userId}/identities`, mit `provider` und `providerKey`, die das zweite Konto in `externalLogins` aufführt), und bestätigen Sie die Adresse des ersten Kontos, wo sie noch aussteht. Die Unternehmensanmeldung öffnet dann das erste Konto, und das zweite kann [gelöscht](admin-api#delete-user) werden.

Ein von einem Administrator gesetztes Passwort weist die Adresse nicht nach. Ebenso wenig, dass die Person dem Link folgt, den ein Administrator mit [`send-verification-email`](admin-api#send-verification-email) schickt; er geht nur an eine unbestätigte Adresse.

### Bevor ein Unternehmen auf eine neue Domain wechselt {#before-a-company-moves-to-a-new-domain}

Richten Sie die neue Domain zuerst an seiner Verbindung ein. Nehmen Sie sie in `AllowedDomains` auf, wo die Verbindung solche hat, und bei einer Organisation [verifizieren Sie sie](organizations#domain-verification). Ändern Sie danach die Adressen im Verzeichnis. Eine Verbindung, die `AllowedDomains` ohne die neue Domain hat, weist jeden an ihr ab.

### Eine neue Person braucht einen neuen Eintrag {#a-new-person-needs-a-new-entry}

Soll ein Konto an jemand anderen gehen, benennen Sie den Verzeichniseintrag nicht um. Legen Sie für die neue Person einen neuen Eintrag an und entfernen Sie den alten. Ein umbenannter Eintrag kann die Kennung behalten, mit der sich der Anbieter anmeldet (das OIDC-`sub` oder eine persistente SAML-NameID). Er gilt dann als neuer Name ein und derselben Person: Die erste Unternehmensanmeldung der neuen Person öffnet das Konto, auf dem noch Passwort, Passkeys und zweite Faktoren der früheren Person liegen.

### Was gespeichert wird {#what-is-stored}

Solange die Adresse nicht nachgewiesen ist, trägt das Konto das benutzerdefinierte Attribut `authagonal:server_record_no_registration_can_write:address_moved_not_proven`. Ein Host mit eigenem `IUserStore` muss `CustomAttributes` persistieren. Wo die übrigen benutzerdefinierten Attribute des Kontos keinen Platz dafür lassen, wird der Wechsel der Adresse mit einem SCIM-`400 invalidValue` abgelehnt, und nichts wird geschrieben. Eine Anfrage, die die Person inaktiv setzt, wird deswegen nicht abgelehnt: Die Adresse bleibt, und der Rest wird angewendet. Die Anfrage eines clientbezogenen Tokens wird ebenso angewendet, wo die Person schon inaktiv war und es bleibt.

## Bekannte Einschränkungen {#known-limitations}

- **Gruppengröße:** Eine Gruppe ist auf `Auth:MaxScimGroupMembers` (Standard 10.000) begrenzt, und der Speicheranbieter hat eine eigene Grenze, weil eine Gruppe als ein Element gespeichert wird: 1 MiB bei Azure Table Storage, was die standardmäßigen 10.000 fasst, und 400 KB bei DynamoDB, etwa 10.500 Mitglieder mit IDs von 36 Zeichen. Eine Gruppe, die der Anbieter nicht fassen kann, wird mit `400` `invalidValue` abgelehnt und bleibt unverändert.
- **Keine Bulk-Operationen:** Benutzer und Gruppen müssen einzeln provisioniert werden.
- **Keine Sortierung:** Benutzerauflistungen liefern bei Cursor-Paginierung die Speicherreihenfolge; Gruppenauflistungen sind nach Erstellungsdatum sortiert.
- **Keine Passwortverwaltung:** Per SCIM provisionierte Benutzer authentifizieren sich nur über SSO.
- **Tombstone statt Löschung:** `DELETE` deaktiviert die Ressource und versieht sie mit einem Tombstone (ein späteres `GET` liefert 404, gemäß RFC 7644 §3.6), statt den lokalen Benutzerdatensatz dauerhaft zu entfernen. Für eine endgültige Löschung verwenden Sie die Admin-API.
- **Client-IDs:** Beginnen Sie eine Client-ID nicht mit `organization:`. Die Gruppen der Organisationen werden unter diesem Präfix gespeichert.
- **Gleichzeitiges Anlegen:** Zwei `POST` im selben Moment können zwei Mitgliedern einer Organisation dieselbe `externalId` geben.
- **Eine während des Anlegens vergebene `externalId`:** Ein `POST` an `/scim/v2/Users`, dessen `externalId` ein anderes Konto belegt, während sie geschrieben wird, antwortet mit `500` und lässt das angelegte Konto ohne `externalId`-Index und ohne Provisionierung in die Apps zurück. Ein wiederholter `POST` antwortet wegen seines `userName` mit `409`.
- **Eine doppelt abgewiesene Änderung:** Ein `PUT` oder `PATCH`, das eine `externalId` an ein anderes Konto verliert und sein eigenes Konto nicht zurückschreiben kann, weil es inzwischen erneut beschrieben wurde oder weil die Adresse, die es hatte, seither vergeben ist, antwortet mit `500`, und die Änderung bleibt angewendet, einschließlich der `externalId` am Konto, während der Index weiter das andere Konto nennt. Nichts, was auf den Schreibvorgang folgt, läuft: Eine Änderung, die das Konto deaktiviert hat, lässt dessen Grants bestehen, bis die Anfrage erneut gesendet wird; diese antwortet mit `200`, widerruft sie und führt die `IAuthHook`s aus. Der Index nennt weiterhin das andere Konto.

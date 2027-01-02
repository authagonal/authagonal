---
layout: default
title: Provisionierung
locale: de
---

# TCC-Provisionierung

Authagonal provisioniert Benutzer in nachgelagerte Anwendungen nach dem Muster **Try-Confirm-Cancel (TCC)**. So stimmen alle Apps zu, bevor ein Benutzer Zugriff erhält, und lehnt eine App ab, wird sauber zurückgerollt.

## Wann die Provisionierung läuft {#when-provisioning-runs}

Die Provisionierung läuft automatisch, sobald ein Benutzer angelegt wird, unabhängig vom Weg, auf dem er angelegt wird; nur ein eingeladener Benutzer wird nicht bei der Einladung provisioniert, sondern bei seiner ersten Autorisierung über einen Client mit `ProvisioningApps`:

| Endpunkt | Auslöser |
|---|---|
| `POST /api/v1/profile/` | Anlegen eines Benutzers durch einen Administrator |
| `POST /api/auth/register` | Selbstregistrierung |
| SAML ACS (`POST /saml/{id}/acs`) | Erster SSO-Login (neuer Benutzer) |
| OIDC-Callback (`GET /oidc/callback`) | Erster SSO-Login (neuer Benutzer) |
| SCIM (`POST /scim/v2/Users`) | Provisionierung durch den Identity Provider |
| `GET /connect/authorize` | Erste Autorisierung über einen Client mit `ProvisioningApps` |

Bereits provisionierte Kombinationen aus App und Benutzer werden übersprungen (nachverfolgt in der Tabelle `UserProvisions`). Eine [Zulassung zur Organisation](#organization-admission) über SCIM fragt jede App erneut, und ein organisationsbezogenes `POST` mit `active: false` legt das Konto an, ohne eine App zu fragen.

Die Pfade zum Anlegen von Benutzern provisionieren in **jede konfigurierte App**. Der Authorize-Endpunkt provisioniert nur in die Apps der Liste `ProvisioningApps` des Clients.

**Bei Ablehnung:** Lehnt irgendeine Provisionierungs-App den Benutzer in der Try-Phase ab, schlägt ein Callback fehl oder scheitert die Transaktion nach den Confirms, wird jede App, die etwas für den Benutzer halten könnte, abgebrochen oder kompensiert (siehe [Fehlschlag und Kompensation](#failure-and-compensation)), und der neu angelegte Benutzer wird durch einen einzigen Rollback zurückgerollt, den die Pfade zum Anlegen von Benutzern gemeinsam nutzen (siehe [Rollback eines angelegten Benutzers](#rollback-of-a-created-user)). Der Benutzer landet in Authagonal und in jeder provisionierten App oder in keiner. Das verhindert halb angelegte Benutzer. Was der Aufrufer sieht, hängt vom Pfad ab:

| Pfad | Antwort |
|---|---|
| Anlegen durch einen Administrator (`POST /api/v1/profile/`), Selbstregistrierung | `422 Unprocessable Entity` mit dem Ablehnungsgrund |
| SAML ACS, OIDC-Callback | `400 Bad Request`, `{ "error": "provisioning_rejected", "message": "..." }` |
| Anlegen per SCIM, client-bezogen | SCIM-`400`, `scimType: invalidValue`, mit einer festen Meldung (der Text der nachgelagerten App wird nicht an den Identity Provider zurückgegeben) |
| SCIM, organisationsbezogen | Siehe [Zulassung zur Organisation](#organization-admission) |
| Bestätigung der Übernahme eines passwortlosen Kontos | `400 provisioning_rejected` als JSON bzw. bei einem Klick im Browser eine Weiterleitung auf `/login?error=provisioning_rejected&error_description=...` (siehe [Upgrade eines Benutzers](user-upgrade)) |
| `GET /connect/authorize` | Weiterleitung zurück zum Client mit `error=access_denied` |

Der Request zum Anlegen durch einen Administrator akzeptiert `skipProvisioning: true`, gedacht für einen eigenen Aufrufer, der selbst das Ziel der Provisionierung ist und nicht möchte, dass sein eigener Callback erneut aufgerufen wird, während er den Benutzer gerade einrichtet. Für diesen Benutzer wird dann nichts provisioniert, und es werden keine Apps aufgerufen.

## Konfiguration {#configuration}

### 1. Provisionierungs-Apps definieren
{: id="1-define-provisioning-apps"}

In `appsettings.json`:

```json
{
  "ProvisioningApps": {
    "my-backend": {
      "CallbackUrl": "https://api.example.com/provisioning",
      "ApiKey": "secret-bearer-token",
      "TryTimeoutSeconds": 60
    }
  }
}
```

`ReceiveGroups` ist optional (Standard `false`): Die App erhält dann auch [Gruppen-Callbacks](#group-callbacks).

`TryTimeoutSeconds` ist optional (Standard 60). Der Wert gilt in voller Länge für das Try, wenn SCIM jemanden zu einer Organisation hinzufügt oder wieder zulässt, und für `/groups/try`; jedes andere Try (Registrierung, Anmeldung, Anlegen durch einen Admin) wird spätestens nach 10 Sekunden aufgegeben, was auch immer der Wert besagt. Erhöhen Sie ihn, wenn die nachgelagerte App während dieser beiden echte Arbeit leistet. Confirm, Cancel und Deprovision verwenden immer ein kurzes festes Timeout (10 Sekunden), das sich nicht einstellen lässt; diese Aufrufe sollten immer günstig sein. Ein in der Konfiguration gesetzter Wert von null oder weniger verhindert den Start des Hosts; die Meldung nennt die Einstellung.

Der Konfigurationsabschnitt `ProvisioningApps` wird nur gelesen, wenn kein `IProvisioningAppStore` registriert ist. Die Provider für Azure Table, AWS und SQL registrieren jeweils einen, und die Bibliothek ermittelt die Apps dann stattdessen aus dem Speicher (siehe [Eigene Ermittlung der Apps](#custom-app-resolution)). Mit einem persistenten Provider definieren Sie Apps daher über die Admin-API statt in `appsettings.json`.

### 2. Apps Clients zuordnen
{: id="2-assign-apps-to-clients"}

Jeder Client legt über das Feld `provisioningApps` seines Client-Datensatzes fest, in welche Apps seine Benutzer provisioniert werden müssen. Setzen Sie es über die Client-Admin-API (die Seed-Konfiguration `Clients` enthält dieses Feld nicht). Beim Anlegen eines Clients wird der gesamte Datensatz gebunden, und `PUT /api/v1/clients/{clientId}` führt die gesendeten Felder mit dem gespeicherten Client zusammen. Ein Request, der nur `provisioningApps` enthält, lässt den Rest des Clients also unverändert:

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

Autorisiert sich ein Benutzer über `web-app`, wird er in `my-backend` provisioniert, sofern das noch nicht geschehen ist.

## TCC-Protokoll {#tcc-protocol}

Authagonal ruft Ihren Provisionierungs-Endpunkt mit drei Arten von HTTP-Aufrufen auf. Alle verwenden `POST` mit JSON-Body und `Authorization: Bearer {ApiKey}`.

### Phase 1: Try {#phase-1-try}

**Request:** `POST {CallbackUrl}/try`

```json
{
  "transactionId": "a1b2c3d4...",
  "userId": "user-id",
  "email": "user@example.com",
  "firstName": "Jane",
  "lastName": "Doe",
  "organizationId": "org-id-or-null",
  "customAttributes": { "key": "value" }
}
```

Felder mit dem Wert null (auch `customAttributes`, wenn der Benutzer keine hat) werden im Payload weggelassen. `organizationId` ist die des Kontos selbst und wird weggelassen, solange die Person in dieser Organisation gesperrt oder aus ihr entfernt ist.

**Erwartete Antworten:**

| Status | Body | Bedeutung |
|---|---|---|
| `200` | `{ "approved": true }` | Der Benutzer kann provisioniert werden. Die App legt einen **ausstehenden** Datensatz an. |
| `200` | `{ "approved": false, "reason": "..." }` | Der Benutzer wird abgelehnt. Es wird kein Datensatz angelegt. |
| `2xx` | Leerer Body | Wird als Zustimmung behandelt. |
| `2xx` | Nicht auswertbarer Body | Wird als Zustimmung behandelt, außer bei einer [Zulassung zur Organisation](#organization-admission). |
| Nicht 2xx | Beliebig | Wird als Fehlschlag behandelt. |

Geben Sie einen expliziten `approved`-Wert zurück. Eine Antwort, deren Body sich nicht als JSON lesen lässt, gilt als Zustimmung; ein falsch konfigurierter Endpunkt, der mit `200` und einer HTML-Seite antwortet, stimmt also jedem Benutzer zu. Eine [Zulassung zur Organisation](#organization-admission) ist die Ausnahme: Dort ist das ein Fehlschlag.

Die `transactionId` identifiziert diesen Provisionierungsversuch. Ihre App sollte sie zusammen mit dem ausstehenden Datensatz speichern.

Eine zustimmende Antwort kann außerdem `organizationId`, `customAttributes` und `emailVerified` zurückgeben. Authagonal führt sie mit dem Benutzer zusammen: `organizationId` wird nur übernommen, wenn der Benutzer noch keine hat (spätere Apps in derselben Transaktion sehen die frühere Zuordnung), Einträge in `customAttributes` werden Schlüssel für Schlüssel zusammengeführt, und `emailVerified: true` markiert die E-Mail-Adresse des Benutzers als bestätigt (verwenden Sie das, wenn die nachgelagerte App die Adresse bereits verifiziert hat; die Selbstregistrierung überspringt dann die Bestätigungs-E-Mail). Sowohl `organizationId` als auch die Attribute gelangen in die Tokens (Claim `org_id`; benutzerdefinierte Attribute über die Scope-Konfiguration `UserClaims`). Die zusammengeführten Werte werden am Benutzer gespeichert, sobald jede App bestätigt hat. Bei einer [Zulassung zur Organisation](#organization-admission) wird `organizationId` ignoriert.

Sie kann außerdem `alreadyExists: true` zurückgeben (ein boolescher Wert, ohne Angabe `false`), um mitzuteilen, dass die App diesen Benutzer schon vor dieser Transaktion führte, so wie ein durch eine Migration übernommener Benutzer ohne Provisionierungsdatensatz geführt wird. Siehe [Apps, die der Benutzer bereits hatte](#apps-the-user-already-had).

### Phase 2: Confirm {#phase-2-confirm}

Wird nur aufgerufen, wenn **alle** Apps in der Try-Phase `approved: true` zurückgegeben haben.

**Request:** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Erwartete Antwort:** `2xx` (beliebiger Body). Ihre App macht aus dem ausstehenden Datensatz einen bestätigten. Eine Antwort außerhalb von 2xx oder ein Timeout (10 Sekunden) gilt als fehlgeschlagenes Confirm. Nur der Status wird gelesen, die Größe des Bodys spielt also keine Rolle. Eine erfolgreiche Antwort bedeutet, dass Ihre App das Konto des Benutzers jetzt führt, unabhängig davon, was sie auf `/try` geantwortet hat: siehe [Apps, die der Benutzer bereits hatte](#apps-the-user-already-had).

### Phase 3: Cancel {#phase-3-cancel}

Wird aufgerufen, wenn die Transaktion fehlschlägt, um aufzuräumen, was sie hinterlassen hat:

- Wurde das Try **irgendeiner** App abgelehnt, ist es fehlgeschlagen (eine Antwort über 1 MiB gilt als Fehlschlag) oder hat es das Zeitlimit überschritten, **erhält jede App, die bereits ein Try bekommen hat, ein Cancel**: die Apps, deren Try erfolgreich war, und ebenso die App, deren Try fehlgeschlagen ist, denn sie kann bereits Arbeit geleistet haben, bevor die Ablehnung oder der Fehler Authagonal erreichte (ein Try mit Zeitüberschreitung kann insbesondere auf Seiten der App noch abgeschlossen worden sein).
- Schlägt das Confirm einer App fehl, erhalten die fehlgeschlagene App und jede noch nicht bestätigte App ein Cancel (siehe [Bei einem teilweise fehlgeschlagenen Confirm](#on-partial-confirm-failure)).

Weil auch die fehlgeschlagene App ein Cancel erhält, kann ein Cancel eine App erreichen, die zur `transactionId` keinen Datensatz hält; beantworten Sie es trotzdem mit `2xx`. Eine App, die den Benutzer bereits hielt, kann nach ihrem Confirm ein Cancel erhalten (siehe [Apps, die der Benutzer bereits hatte](#apps-the-user-already-had)).

**Request:** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Erwartete Antwort:** `200` (beliebiger Body). Ihre App löscht den ausstehenden Datensatz.

Ein Cancel, das fehlschlägt, wird sofort noch einmal gesendet; schlägt auch das fehl, protokolliert Authagonal den Fehler und macht weiter: Danach wird ein Cancel nie wiederholt, weil das eigene Ablaufen unbestätigter Datensätze in Ihrer App dies abdeckt. Ihre App sollte zur Absicherung **unbestätigte Datensätze nach einer TTL aufräumen** (z. B. nach 1 Stunde).

## Ablaufdiagramm {#flow-diagram}

```
Authorize Endpoint
    │
    ├─ User authenticated ✓
    ├─ Client requires apps: [A, B]
    ├─ User already provisioned into: [A]
    ├─ Need to provision: [B]
    │
    ├─ TRY B ──────────► App B: create pending record
    │   └─ approved: true
    │
    ├─ CONFIRM B ──────► App B: promote to confirmed
    │   └─ 200 OK
    │
    ├─ Store provision record (userId, "B")
    ├─ Issue authorization code
    └─ Redirect to client
```

### Bei einem Fehlschlag {#on-failure}

```
    ├─ TRY A ──────────► App A: create pending record
    │   └─ approved: true
    │
    ├─ TRY B ──────────► App B: rejects
    │   └─ approved: false, reason: "No license available"
    │
    ├─ CANCEL A ───────► App A: delete pending record
    ├─ CANCEL B ───────► App B: delete whatever its try left
    │
    └─ Redirect with error=access_denied
```

### Bei einem teilweise fehlgeschlagenen Confirm {#on-partial-confirm-failure}

Schlägt ein Confirm fehl, rollt Authagonal die gesamte Transaktion zurück:

1. Die fehlgeschlagene App und jede App, die noch nicht bestätigt hat, erhalten `POST {CallbackUrl}/cancel`.
2. Die fehlgeschlagene App, danach jede App, die **in dieser Transaktion** bereits bestätigt hat (die zuletzt bestätigte zuerst), werden mit `DELETE {CallbackUrl}/users/{userId}` kompensiert (derselbe Aufruf wie beim [Deprovisionieren](#deprovisioning)). Auch bei der fehlgeschlagenen App wird gelöscht, weil ihr Confirm möglicherweise angekommen ist, bevor der Fehler Authagonal erreichte (ein Timeout, eine bei der Antwort abgebrochene Verbindung), und Cancel bei einer App, die ihr Confirm hinter sich hat, nichts bewirkt. Apps, in die der Benutzer durch eine frühere Transaktion provisioniert wurde, bleiben unberührt (siehe [Apps, die der Benutzer bereits hatte](#apps-the-user-already-had)).
3. Es wird ein Provisionierungsfehler ausgelöst, und der aufrufende Pfad rollt den neu angelegten Benutzer zurück (bzw. antwortet beim Authorize-Endpunkt mit einem Fehler).

Für eine Transaktion, deren Confirm fehlgeschlagen ist, wird kein Provisionierungsdatensatz geschrieben; ein erneuter Versuch spricht also wieder alle Apps an.

Dieselbe Kompensation läuft, wenn nach den Confirms etwas fehlschlägt: das Schreiben der Provisionierungsdatensätze oder das Speichern der Werte, die die Apps mit dem Benutzer zusammengeführt haben (`organizationId`, `customAttributes`, `emailVerified`). Jede App, die in dieser Transaktion bestätigt hat, erhält das `DELETE`, und die Provisionierungsdatensätze, die die Transaktion geschrieben hat, werden entfernt.

## Fehlschlag und Kompensation {#failure-and-compensation}

| Wo es fehlschlägt | Was Authagonal tut |
|---|---|
| Vor dem ersten Try (die Liste der Apps oder die Provisionierungsdatensätze des Benutzers lassen sich nicht lesen, oder eine App hat keine Konfiguration) | Es wurde nichts aufgerufen, also wird auch nichts abgebrochen. Es wird ein Provisionierungsfehler ausgelöst, und der Aufrufer rollt zurück. |
| Ein Try wird abgelehnt, schlägt fehl oder überschreitet das Zeitlimit | Jede App, die bereits ein Try erhalten hat, die fehlgeschlagene eingeschlossen, erhält `/cancel`. |
| Ein Confirm schlägt fehl | Die fehlgeschlagene App und jede unbestätigte App erhalten `/cancel`; die fehlgeschlagene App und jede App, die vor ihr bestätigt hat, erhalten `DELETE`. |
| Das Schreiben der Provisionierungsdatensätze oder das Speichern der Zusammenführung schlägt fehl | Jede App, die in dieser Transaktion bestätigt hat, erhält `DELETE`. |
| Ein kompensierendes `DELETE` wird nicht erledigt | Es wird sofort noch einmal gesendet; wird es auch dann nicht erledigt, ist es **geschuldet** (siehe unten). |

Jeder Fehler innerhalb der Provisionierung, auch ein Lesezugriff auf den Speicher vor dem ersten Try, erreicht den Aufrufer als Provisionierungsfehler, sodass der Rollback des Aufrufers läuft. Die Kompensation läuft auch dann, wenn der auslösende Request abgebrochen wurde: Ein Client, der auflegt, kann kein Konto in einer App zurücklassen.

### Kompensierende DELETEs und geschuldete Löschungen {#compensating-deletes-and-owed-deletes}

Ein kompensierendes `DELETE {CallbackUrl}/users/{userId}` ist **erledigt**, wenn die App mit `2xx` oder `404` antwortet (sie hält kein Konto für diesen Benutzer, und genau darum ging es beim Löschen). Jede andere Antwort oder keine Antwort bedeutet: nicht erledigt.

Ein `DELETE`, das nicht erledigt ist, wird sofort erneut gesendet. Schlägt auch das fehl, wird es als **geschuldet** festgehalten: ein Datensatz pro Benutzer und App, in einer eigenen Tabelle (`OwedCompensations`, in Azure Table Storage, DynamoDB und SQL gleichermaßen), die nie als Provisionierungsdatensatz gelesen wird, sodass ein geschuldetes Löschen nie mit der Provisionierung des Benutzers in diese App verwechselt wird. Der Datensatz enthält die Transaktions-ID, den Zeitpunkt, zu dem das Löschen geschuldet wurde, die Anzahl der Wiederholungen und die letzte Antwort der App.

Der Wiederholungsdienst für geschuldete Kompensationen sendet das `DELETE` dann erneut, bis die App mit `2xx` oder `404` antwortet, und entfernt den Datensatz. Er:

- sendet es erstmals eine Minute, nachdem es geschuldet wurde, und wartet nach jedem fehlgeschlagenen Versuch doppelt so lange, bis zu einer Stunde; bei einer Stunde bleibt er stehen und **gibt nie auf**, wobei er jeden Versuch und die Antwort der App protokolliert;
- läuft nur auf dem Cluster-Leader (ein einzelner Knoten ist immer der Leader) und liest die Tabelle der geschuldeten Löschungen alle fünf Minuten, wenn nichts früher fällig ist;
- versucht es weiter bei einer App, die nicht mehr konfiguriert ist, denn das Löschen ist weiterhin geschuldet, solange beim Host mindestens eine App konfiguriert ist;
- verwirft ein geschuldetes Löschen ungesendet, wenn der Benutzer inzwischen erneut in diese App provisioniert wurde (ein Provisionierungsdatensatz, der neuer ist als die Schuld), weil das Senden das Konto löschen würde, das die spätere Transaktion angelegt hat;
- wird von `AddAuthagonal` registriert. Ein Host, der mit `AddAuthagonalCore` aufbaut und eigene Speicher registriert, registriert ihn mit `AddHostedService<OwedCompensationRetrier>()`; ein Host, der keinen `IOwedCompensationStore` registriert, kann nichts schulden: Der Wiederholungsdienst beendet sich sofort, und eine ausgleichende DELETE-Anfrage, die zweimal fehlschlägt, wird nur auf Error-Ebene protokolliert und verworfen; das App-Konto bleibt zurück und muss von Hand entfernt werden. Ein solcher Host sollte einen `IOwedCompensationStore` registrieren.

Ein Host ohne konfigurierte Provisionierungs-App liest die Tabelle `OwedCompensations` nie und bekommt von alledem nichts zu sehen. Löschungen, die noch aus der Zeit mit einer App ausstehen, bleiben gespeichert und werden wieder bearbeitet, sobald eine App konfiguriert ist. `OwedCompensations` gehört zu den [Backup](backup-restore#default-tables)-Tabellen der Standardkonfiguration.

### Apps, die der Benutzer bereits hatte {#apps-the-user-already-had}

Eine erzwungene erneute Provisionierung (`ReprovisionAsync`) führt jede App erneut aus, auch dort, wo der Benutzer bereits einen Provisionierungsdatensatz hat. Die Kompensation sendet an eine solche App nie `DELETE`, sondern nur `/cancel`: Eine fehlgeschlagene erneute Provisionierung darf dem Benutzer kein App-Konto wegnehmen, das er heute hat. `/cancel` muss deshalb auch das `/confirm` dieser Transaktion rückgängig machen. Dasselbe gilt, wenn eine andere Transaktion den Benutzer in der App vermerkt hat, während diese lief (dieselbe Anfrage zweimal gesendet): Die App erhält `/cancel`, und der Datensatz bleibt.

Ansonsten kennt Authagonal ein Konto nur aus seinem Provisionierungsdatensatz. Eine App, die den Benutzer ohne einen solchen führte, zum Beispiel eine App, deren Personen mit dem [Migrationswerkzeug](migration) übernommen wurden, teilt das mit, indem sie auf `/try` mit `alreadyExists: true` antwortet. Für diese Transaktion wird die App wie eine behandelt, die der Benutzer bereits hatte: Sie erhält `/cancel` und nie `DELETE`, weder sofort noch als ausstehende Löschung. Der Provisionierungsdatensatz wird weiterhin geschrieben, wenn die Transaktion gelingt, und entfernt, wenn sie fehlschlägt.

Eine solche App schuldet das Konto bei `/confirm` dennoch. Eine erfolgreiche Antwort auf `/confirm` bedeutet, dass die App das Konto des Benutzers jetzt führt, unabhängig davon, was sie auf `/try` geantwortet hat: Zwischen beiden Aufrufen kann eine andere Anmeldung derselben Person fehlgeschlagen sein und dazu geführt haben, dass das Konto gelöscht wurde. Eine App, die feststellt, dass es nicht mehr da ist, legt es erneut an oder beantwortet `/confirm` mit einem Fehler; dieser lässt die Transaktion fehlschlagen, sodass die nächste Anmeldung erneut fragt.

### Rollback eines angelegten Benutzers {#rollback-of-a-created-user}

Die Pfade, die einen Benutzer anlegen und ihn dann provisionieren, rollen bei einem Fehlschlag der Provisionierung über **einen gemeinsamen Rollback** zurück:

| Aufrufer | Antwort |
|---|---|
| Selbstregistrierung (`POST /api/auth/register`) | `422`, `provisioning_rejected` |
| Anlegen durch einen Administrator (`POST /api/v1/profile/`) | `422`, `provisioning_rejected` |
| SAML ACS | `400`, `provisioning_rejected` |
| OIDC-Callback | `400`, `provisioning_rejected` |
| Anlegen per SCIM (`POST /scim/v2/Users`), client-bezogen | SCIM-`400`, `scimType: invalidValue` |
| SCIM, organisationsbezogen | Siehe [Zulassung zur Organisation](#organization-admission) |

Der Rollback entfernt in dieser Reihenfolge alles, was das Anlegen für diesen Benutzer erzeugt hat: die Provisionierungsdatensätze des Benutzers, den Eintrag im Index der externen ID für SCIM, den das Anlegen gesetzt hat (nur das Anlegen per SCIM setzt einen), und den Benutzer. Ein danach erneut gesendeter Request findet nichts vom ersten vor und gelingt. Jedes Entfernen läuft für sich und nie mit dem Abbruch-Token des Requests, sodass ein Client, der auflegt, den Benutzer nicht halb entfernt zurücklassen kann. Schlägt ein Entfernen fehl, hält das die übrigen nicht auf; sind alle versucht worden, werden die Fehler gemeinsam ausgelöst, sodass ein Aufrufer nie einen Rollback meldet, der nicht stattgefunden hat (die Antwort aus der Tabelle wird dann nicht gesendet). Geschuldete Löschungen gehören nicht zum Rollback: Sie beschreiben Löschungen, die bei nachgelagerten Apps noch zu erledigen sind, und überdauern den Benutzer.

Jeder Aufrufer behält seine eigene Antwort, wie in der Tabelle; nur das Entfernen wird gemeinsam genutzt.

## Zulassung zur Organisation {#organization-admission}

Wenn das [Verzeichnis](scim#organization-scoped-scim) einer Organisation jemanden zu einem `active`-Mitglied macht oder sein geschlossenes Konto öffnet, wird zuvor jede Provisionierungs-App gefragt. Änderungen von Name, Rollen oder Gruppen, Deaktivierung und `DELETE` fragen nicht.

Dies ist eine Transaktion wie jede andere, mit diesen Unterschieden:

- Jede konfigurierte App wird gefragt, auch eine, die die Person bereits hält.
- `organizationId` in `/try` ist die Organisation, der beigetreten wird, unabhängig davon, welche das Konto selbst hat.
- **Stimmen Sie einem `/try` für jemanden zu, den Sie in dieser Organisation bereits zählen, ohne einen zweiten Platz zu belegen.**
- **`/cancel` muss sowohl das `/confirm` dieser Transaktion als auch ihr `/try` rückgängig machen.** An eine App, die die Person bereits hielt, wird nie `DELETE` gesendet (siehe [Apps, die der Benutzer bereits hatte](#apps-the-user-already-had)).
- Eine `2xx`-Antwort mit einem nicht lesbaren Body ist ein Fehlschlag, keine Zustimmung. Ein leerer Body stimmt zu.
- `organizationId` in der Antwort wird ignoriert. `customAttributes` und `emailVerified` werden zusammengeführt und wieder entfernt, wenn die Zulassung fehlschlägt.
- Die Mitgliedschaft wird geschrieben, nachdem jede App bestätigt hat. Schlägt dieser Schreibvorgang fehl, werden die Apps wie bei einem fehlgeschlagenen Confirm kompensiert.

| Ergebnis | SCIM-Antwort |
|---|---|
| Eine App antwortet mit `"approved": false` | `400 invalidValue`, mit dem `reason` der App |
| Jeder andere Fehlschlag | `503`; die Anfrage kann erneut gesendet werden |

In beiden Fällen wird niemand hereingelassen, und ein für die Anfrage angelegtes Konto wird entfernt.

**Ihr eigener Orchestrator.** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` hat eine Standardimplementierung, die `ReprovisionAsync` und dann `commit` ausführt. Eine bestehende Implementierung kompiliert weiterhin, ihre Apps erfahren aber die Organisation nicht und behalten ihren Platz, wenn `commit` fehlschlägt. Überschreiben Sie die Methode, wenn eine App Plätze zählt. Führen Sie `commit` erst aus, nachdem jede App zugestimmt hat. Für ein `400` mit dem Grund der App lösen Sie eine `ProvisioningException` mit `Refused = true` aus; jeder andere Fehlschlag ergibt ein `503`.

## Gruppen-Callbacks {#group-callbacks}

Eine App mit `ReceiveGroups` wird zu jeder Änderung gefragt, die ein Verzeichnis an den [SCIM-Gruppen](scim#groups) einer Organisation vornimmt, und kann sie ablehnen. Die Gruppen client-bezogener Tokens werden nicht gesendet. Die Aufrufe sind `POST {CallbackUrl}/groups/try`, dann `/groups/confirm` oder `/groups/cancel`, mit `Authorization: Bearer {ApiKey}`.

Ein Design-Werkzeug, das jedem Mitglied von `Design team` einen Platz in einem Lizenzpool gibt, erhält dies an `/groups/try`:

```json
{
  "transactionId": "a1b2c3d4...",
  "organizationId": "org_acme",
  "change": "upsert",
  "group": { "id": "group-id", "externalId": "directory-group-id", "displayName": "Design team" },
  "addMembers": ["user-id-1", "user-id-2"],
  "removeMembers": []
}
```

`change` ist `upsert` oder `delete`. `externalId` wird weggelassen, wenn die Gruppe keine hat. Eine Löschung führt die Mitglieder der Gruppe in `removeMembers` auf. `/groups/confirm` hat denselben Body, mit den Mitgliedern so, wie sie geschrieben wurden. `/groups/cancel` hat:

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

Antworten auf `/groups/try`:

| Status | Body | Bedeutung |
|---|---|---|
| `2xx` | Leer oder `{ "approved": true }` | Zugestimmt. |
| `2xx` | `{ "approved": false, "reason": "..." }` | Die Änderung wird abgelehnt. |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | Zugestimmt, außer für diese Personen. |
| `2xx` | Ein nicht lesbarer Body | Fehlschlag. |
| Nicht 2xx | Beliebig | Fehlschlag. |

- Die Reihenfolge ist: das `/groups/try` jeder App, dann wird die Gruppe geschrieben, dann das `/groups/confirm` jeder App.
- Eine Ablehnung ist für das Verzeichnis ein `400 invalidValue` mit dem `reason`. Die Apps, die zugestimmt hatten, erhalten `/groups/cancel`.
- `refusedMembers` zählt nur für Personen in `addMembers` oder `removeMembers`. Bei `PATCH` wird der Rest der Änderung vorgenommen, und die Antwort ist dann `400`. Bei `POST`, `PUT` und `DELETE` wird die gesamte Änderung abgelehnt.
- Bei einem Fehlschlag bleibt die Gruppe, wie sie war, und die Antwort ist `503`; das Verzeichnis sendet die Anfrage erneut. `/groups/cancel` muss das `/groups/try` oder `/groups/confirm` dieser Transaktion rückgängig machen.
- Ändert sich die Gruppe, während die Apps gefragt werden, so dass die Änderung über das hinausgeht, dem sie zugestimmt haben, werden sie mit einer neuen `transactionId` erneut gefragt. Nach drei Runden ist die Antwort `503`.
- `/groups/try` wartet `TryTimeoutSeconds`; Confirm und Cancel warten 10 Sekunden. Ein fehlgeschlagenes Cancel wird noch einmal gesendet, lassen Sie unbestätigte Datensätze also selbst ablaufen.

Eine Person, die die Organisation verlässt oder gesperrt wird, wird hier nicht gesendet. Die [Organisationsereignisse](organizations#organization-events) `organization.member.removed` und `organization.member.suspended` sind die einzige Benachrichtigung.

## Eigene Ermittlung der Apps {#custom-app-resolution}

Die Bibliothek wählt die Quelle der Apps für Sie:

- Ist ein `IProvisioningAppStore` registriert, was die Provider für Azure Table, AWS und SQL alle tun, stammen die Apps aus dem Speicher (`StoreProvisioningAppProvider`) und werden über die unten beschriebene Admin-API verwaltet.
- Andernfalls werden sie aus dem Konfigurationsabschnitt `ProvisioningApps` gelesen (`ConfigProvisioningAppProvider`).

Registrieren Sie vor `AddAuthagonal` einen eigenen `IProvisioningAppProvider`, um Apps auf andere Weise zu ermitteln, zum Beispiel pro Mandant; der Standard der Bibliothek wird nur hinzugefügt, wenn keiner registriert ist:

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

Der Provider liefert eine Liste von Apps samt ihrer Callback-URLs. Der `TccProvisioningOrchestrator` ruft für jede davon Try/Confirm/Cancel auf.

> **`CallbackUrl` muss standardmäßig öffentlich routbar sein.** Authagonal validiert die URL beim Schreiben und erneut bei jedem Request, den es stellt, und lehnt Ziele unter Loopback, RFC1918, Link-Local sowie `.internal`/`.local` ab (ein Provisionierungs-Callback ist eine vom Server abgerufene URL). Eine Provisionierungs-App, die in Ihrem eigenen Netz läuft, ist eine unterstützte Bereitstellungsform: Tragen Sie sie in [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard) ein.

### Admin-API {#admin-api}

Die im Speicher gehaltenen Apps werden unter `/api/v1/provisioning/apps` verwaltet (Richtlinie `IdentityAdmin`; jede Änderung wird im Audit-Log erfasst):

| Route | Verhalten |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`. Der API-Schlüssel wird nie zurückgegeben, nur `hasApiKey`. `limit` ist das App-Kontingent, null, wenn es keines gibt. |
| `POST /` | Anlegen. `name` und `callbackUrl` sind Pflicht; `apiKey`, `tryTimeoutSeconds` und `receiveGroups` (Standard `false`) sind optional. Es wird eine `appId` mit 12 Zeichen erzeugt. Bei überschrittenem Kontingent `400 provisioning_app_limit`. |
| `PUT /{appId}` | Ersetzt `name`, `callbackUrl` und `tryTimeoutSeconds` (`name` und `callbackUrl` sind wieder Pflicht). Ein weggelassenes oder auf null gesetztes `apiKey` lässt den Schlüssel unverändert; eine leere Zeichenfolge löscht ihn. Ein weggelassenes `receiveGroups` lässt den Wert unverändert. `404 app_not_found` bei einer unbekannten App. |
| `DELETE /{appId}` | `{ "removed": true }`. |
| `POST /{appId}/test` | Sendet ein Try mit einem festen Testbenutzer (`test-user`, `test@example.com`) an die App, mit einem Timeout von 10 Sekunden. Gibt `{ "success", "statusCode", "body" }` zurück (Body auf 1000 Zeichen gekürzt). Verbindungsfehler liefern `success: false, statusCode: 0` statt eines Fehlerstatus. |

`callbackUrl` muss wie oben beschrieben eine absolute `http`- oder `https`-URL auf einem externen Host sein. `tryTimeoutSeconds` wird auf 5 bis 300 Sekunden begrenzt. Die `appId` ist der Wert, den ein Client in `provisioningApps` aufführt.

## Deprovisionierung {#deprovisioning}

Wird ein Benutzer über die Admin-API gelöscht (`DELETE /api/v1/profile/{userId}`) oder per SCIM durch ein client-bezogenes Token deprovisioniert (`DELETE /scim/v2/Users/{id}`, ein Soft Delete, der den Benutzer deaktiviert), ruft Authagonal bei jeder App, in die der Benutzer provisioniert wurde, `DELETE {CallbackUrl}/users/{userId}` mit einem Timeout von 10 Sekunden auf und entfernt den Provisionierungsdatensatz. Das erfolgt nach bestem Bemühen: Fehlschläge werden protokolliert, blockieren das Löschen aber nicht. Eine App, die nicht mehr konfiguriert ist, wird mit einer Warnung übersprungen.

Ein [organisationsbezogenes](scim#organization-scoped-scim) SCIM-`DELETE` ruft keine App auf: Es beendet eine Mitgliedschaft, und das Organisationsereignis `organization.member.removed` teilt das mit.

`ReprovisionAsync` an `IProvisioningOrchestrator` führt Try und Confirm für jede App erneut aus, auch dort, wo der Benutzer bereits provisioniert ist. Die Bibliothek verwendet es, wenn ein passwortloses Konto übernommen wird (siehe [Upgrade eines Benutzers](user-upgrade)); ein einfacher erneuter Login tut das nie.

## Die Upstream-Endpunkte implementieren {#implementing-the-upstream-endpoints}

### Minimalbeispiel (Node.js/Express) {#minimal-example-nodejsexpress}

```javascript
const pending = new Map(); // transactionId → user data

app.post('/provisioning/try', (req, res) => {
  const { transactionId, userId, email } = req.body;

  // Your business logic: can this user be provisioned?
  if (!isAllowed(email)) {
    return res.json({ approved: false, reason: 'Domain not allowed' });
  }

  // Store pending record with TTL
  pending.set(transactionId, { userId, email, createdAt: Date.now() });

  res.json({ approved: true });
});

app.post('/provisioning/confirm', (req, res) => {
  const { transactionId } = req.body;
  const data = pending.get(transactionId);

  if (data) {
    createUser(data); // Promote to real record
    pending.delete(transactionId);
  }

  res.sendStatus(200);
});

app.post('/provisioning/cancel', (req, res) => {
  pending.delete(req.body.transactionId);
  res.sendStatus(200);
});

// Cleanup unconfirmed records older than 1 hour
setInterval(() => {
  const cutoff = Date.now() - 3600000;
  for (const [id, data] of pending) {
    if (data.createdAt < cutoff) pending.delete(id);
  }
}, 600000);
```

---
layout: default
title: Sicherung und Wiederherstellung
locale: de
---

# Sicherung und Wiederherstellung

Authagonal stellt zwei CLI-Werkzeuge zum Sichern und Wiederherstellen von Daten in Azure Table Storage bereit. Beide sind .NET-Konsolenanwendungen im Verzeichnis `tools/` und beide sind schlanke Hüllen um das NuGet-Paket `Authagonal.Backup`. Hosts, die zeitgesteuerte, mandantenfähige oder nicht dateisystembasierte Sicherungen benötigen, können die Bibliothek direkt verwenden (siehe [Die Bibliothek verwenden](#using-the-library)).

## Sicherung {#backup}

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### Optionen {#options}

| Option | Beschreibung |
|---|---|
| `--connection-string <conn>` | Connection String für Azure Table Storage (oder Umgebungsvariable `STORAGE_CONNECTION_STRING` setzen) |
| `--output <dir>` | Ausgabeverzeichnis (Standard: `./backups`) |
| `--incremental` | Nur Entitäten sichern, die seit der letzten Sicherung geändert wurden |
| `--tables <t1,t2,...>` | Kommagetrennte Liste von Tabellen (Standard: alle Authagonal-Tabellen) |
| `--prefix <prefix>` | Präfix für Tabellennamen (für mandantenfähigen Speicher) |
| `--gzip` | Sicherungsdateien mit gzip komprimieren (`.jsonl.gz`) |
| `--encryption-key <base64>` | 32 Byte langer AES-256-Schlüssel zur Schlüsselverschlüsselung. Verschlüsselt jede Datendatei und die Datei `_tombstones`. Bewahren Sie ihn **außerhalb** des Sicherungsziels auf. Wird auch aus `BACKUP_ENCRYPTION_KEY` gelesen (vorzuziehen; siehe unten). |
| `--manifest-key <base64>` | HMAC-Schlüssel mit mindestens 32 Byte. Signiert das Manifest, sodass die Wiederherstellung nachweisen kann, dass die aufgezeichneten Hashes nicht zusammen mit den Dateien umgeschrieben wurden. Bewahren Sie ihn **außerhalb** des Sicherungsziels auf. Wird auch aus `BACKUP_MANIFEST_KEY` gelesen (vorzuziehen; siehe unten). |
| `--dry-run` | Anzeigen, was gesichert würde, ohne zu schreiben |

Beide Werkzeuge prüfen die gesamte Befehlszeile, bevor sie sich mit irgendetwas verbinden. Ein unbekanntes Argument, eine Option ohne ihren Wert oder ein Wert, den sie nicht lesen können (ein Schalter, dem etwas anderes als `true` oder `false` übergeben wird, ein unbekannter `--mode`), wird gemeldet, und das Werkzeug beendet sich mit `1`. Ein Schalter für sich allein bedeutet `true`, `--DryRun` ist dasselbe wie `--dry-run`, bei Namen und Werten von Schaltern und Modi wird die Groß- und Kleinschreibung ignoriert, `--name=value` funktioniert ebenso wie `--name value`, und `--help` listet die Optionen auf.

### Ausgabeformat {#output-format}

Jede Sicherung legt ein Verzeichnis mit Zeitstempel an:

```
backups/
  20260329-120000/          (full backup)
    Users.jsonl
    Clients.jsonl
    Grants.jsonl
    ...
    _manifest.json
  20260329-180000-incr/     (incremental, compressed)
    Users.jsonl.gz
    _tombstones.jsonl.gz
    _manifest.json
```

Mit `--prefix` werden Sicherungen eine Ebene tiefer unter dem Präfix abgelegt: `backups/acmecorp/20260329-120000/`.
Das verhindert, dass zwei vollständige Sicherungen verschiedener Mandanten, die in derselben Sekunde im selben `--output`-Verzeichnis
landen, kollidieren. Die Sicherungs-ID selbst ist weiterhin ein bloßer Zeitstempel `yyyyMMdd-HHmmss[-incr]` mit
Sekundenauflösung und ohne Präfix. Ohne die Verschachtelung würden zwei Präfixe, die innerhalb derselben Sekunde gesichert werden,
also dieselbe ID und damit dasselbe Verzeichnis erhalten. Richten Sie `--input` auf das verschachtelte Verzeichnis, um daraus
wiederherzustellen (`--input backups/acmecorp/20260329-120000`); Läufe ohne Präfix sind nicht betroffen und behalten das oben gezeigte flache Layout.

Jede `.jsonl`-Datei enthält ein JSON-Objekt pro Zeile (eines pro Tabellenentität). Mit `--gzip` werden die Dateien als `.jsonl.gz` komprimiert. `_manifest.json` hält die Sicherungs-ID, den Zeitstempel, den Modus (`full` oder `incremental`), die Komprimierung, die Watermark für inkrementelle Sicherungen, die Anzahl der Entitäten pro Tabelle, die Anzahl der Tombstones, welche Tabellen (falls vorhanden) über das Änderungsprotokoll gelesen wurden (`ChangeLogTables`; null bedeutet vollständige Abdeckung durch einen Scan) sowie SHA-256-Hashes der Dateien zur Integritätsprüfung fest.

Inkrementelle Sicherungen schreiben zusätzlich eine Datei `_tombstones.jsonl(.gz)`, die Löschungen seit der Watermark festhält: eine Zeile pro gelöschter Zeile mit `Table`, `PartitionKey`, `RowKey` und `DeletedAt`. Die Wiederherstellung spielt diese ab, damit gelöschte Zeilen nicht wiederauferstehen (siehe [Tombstones abspielen](#tombstone-replay)).

Entitätswerte bleiben bei Hin- und Rückweg exakt erhalten: Jede gesicherte Zeile trägt eine Formatmarkierung `"@v"` und für jede Spalte, die JSON nicht eindeutig darstellen kann, eine explizite Annotation `"{column}@odata.type"` (`Edm.Guid`, `Edm.DateTime`, `Edm.Binary`, `Edm.Int64`, `Edm.Double`). Die Wiederherstellung schreibt daher die ursprünglichen Typen zurück, statt in Zeichenketten umgewandelte oder neu abgeleitete Werte.

### Integritätsprüfung {#integrity-verification}

Jedes Sicherungsmanifest enthält ein Dictionary `FileHashes`, das Dateinamen ihren SHA-256-Hashes zuordnet. Die Wiederherstellung prüft die gesamte Sicherung, bevor sie irgendetwas ändert: Jede Datei im Geltungsbereich, einschließlich der Tombstone-Datei, wird in eine temporäre Datei kopiert, gegen ihren aufgezeichneten Hash geprüft, entschlüsselt, entpackt und Zeile für Zeile geparst, und die Zeilen werden dann aus denselben Kopien geschrieben, sodass genau die geprüften Bytes geschrieben werden. Eine Datei, die eines davon nicht besteht, eine Datendatei, die im Manifest fehlt, oder eine im Manifest aufgeführte Datei, die im Speicher fehlt, führt zur Ablehnung der Wiederherstellung, wobei das Ziel unberührt bleibt und die Meldung die Datei nennt. `--dry-run` führt dieselben Prüfungen aus. Sicherungen, die vor Einführung der Integritäts-Hashes geschrieben wurden (ohne `FileHashes`), lassen sich nicht prüfen und werden abgelehnt, sofern nicht `--allow-unverified` angegeben ist. Eine Sicherung, die nichts erfasst hat (jede Tabelle und die Anzahl der Tombstones bei null), schreibt keine Datei und hat daher keinen Hash; sie lässt sich ohne diese Option wiederherstellen, und eine darin gefundene Datei wird als nicht aufgeführt abgelehnt. Eine Sicherungs-ID ohne Manifest und ohne Dateien wird als nicht gefunden abgelehnt, welche Optionen auch gesetzt sind. Eine Sicherung, deren Manifest für eine Tabelle im Geltungsbereich Zeilen verzeichnet, die keine Datendatei hat, wird in jedem Wiederherstellungsmodus abgelehnt, ob die Prüfung ein- oder ausgeschaltet ist; mit `--tables` lassen sich die anderen Tabellen wiederherstellen, es sei denn, das Manifest verzeichnet auch einen Hash für die fehlende Datei, was die gesamte Wiederherstellung ablehnt, solange die Prüfung eingeschaltet ist. Zusammenführung und Rollup lehnen eine solche Eingabe ebenfalls ab, und auch eine, deren Datendatei für eine mit Zeilen verzeichnete Tabelle keine enthält. Eine Sicherung, deren Manifest Löschungen verzeichnet und die keine Tombstone-Datei enthält, wird an denselben Stellen abgelehnt, da die gelöschten Zeilen sonst bleiben würden; `--tables` hebt das nicht auf. `RestoreOptions.ApplyTombstones = false` stellt ihre Zeilen ohne die Löschungen wieder her (`Authagonal.Restore` hat dafür keine Option), es sei denn, das Manifest verzeichnet einen Hash für die fehlende Datei und die Prüfung ist eingeschaltet. Die Prüfung lässt sich programmatisch über `RestoreOptions.VerifyIntegrity` (Standard `true`) abschalten; auch dann werden alle Dateien gelesen und geparst, bevor sich irgendetwas ändert.

Bevor die erste Tabelle angefasst wird, wird jeder Tabellenname, den die Wiederherstellung schreiben würde, einschließlich `--prefix`, gegen die Regeln von Azure geprüft (3 bis 63 Buchstaben und Ziffern, nicht mit einer Ziffer beginnend und nicht `tables`), auch bei einem Testlauf.

Die Tabellen werden dann nacheinander in der Reihenfolge des Tabellenumfangs angewandt (`Users` zuerst), die Löschungen jeder Tabelle nach ihren Zeilen. Fällt der Speicherdienst mittendrin aus, nennt der Fehler die abgeschlossenen Tabellen, die gerade bearbeitete und die nicht begonnenen; führen Sie die Wiederherstellung erneut aus, sobald die Ursache behoben ist. Eine einzelne Zeile, die der Dienst zurückweist (eine 4xx-Antwort), wird als Fehler gezählt, und die Wiederherstellung läuft weiter. Ein Testlauf kann eine Zurückweisung nicht vorhersagen, sodass seine Zahlen von denen des echten Laufs abweichen können: Er zählt die Zeile als wiederhergestellt, und wenn die Zeile gelöscht und dann neu angelegt wurde, lässt er die Löschung aus, die der echte Lauf anwendet, wenn die neue Zeile zurückgewiesen wird. Das temporäre Verzeichnis (`TMPDIR`) braucht Platz für alle Dateien im Geltungsbereich gleichzeitig, in ihrer gespeicherten Größe. Die Kopien enthalten, was das Archiv enthält (Chiffrat bei einer verschlüsselten Sicherung), werden beim Ende der Wiederherstellung entfernt und werden unter Linux und macOS, nicht aber unter Windows, nur für ihren Eigentümer lesbar angelegt; unter Linux und macOS haben sie, solange sie geöffnet sind, keinen Namen auf der Platte, sodass ein abgebrochener Prozess keine zurücklässt.

### Schlüssel per Umgebungsvariable übergeben, nicht auf der Befehlszeile {#pass-the-keys-by-environment-variable-not-on-the-command-line}

Beide Werkzeuge lesen `BACKUP_ENCRYPTION_KEY` und `BACKUP_MANIFEST_KEY`, und eine zeitgesteuerte Sicherung sollte diese verwenden.

Ein Flag wird Teil der Befehlszeile des Prozesses. In Kubernetes bedeutet das, dass die CronJob-Spezifikation den base64-kodierten
KEK und den HMAC-Schlüssel wörtlich enthält, sodass jeder mit `get`/`list` auf CronJobs oder Pods in diesem Namespace beide
mit `kubectl get cronjob -o yaml` lesen kann. Das ist ein weit größerer Kreis von Principals als die Inhaber des Secrets, und einer,
der routinemäßig schreibgeschützten Dashboards und CI-Dienstkonten gewährt wird. Dieselben Werte sind in
`/proc/<pid>/cmdline` für jeden Prozess auf dem Knoten sichtbar sowie in jeder Shell-Historie oder jedem CI-Log, in dem der Befehl
zusammengesetzt wurde. `--connection-string` hatte genau aus diesem Grund einen Weg über die Umgebung; die beiden Schlüssel, die
das Archiv schützen, hatten ihn nicht.

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

Sind beide gesetzt, hat das Flag weiterhin Vorrang; eine interaktive einmalige Wiederherstellung braucht also keine Änderung.

Hashes belegen, dass das Archiv zum Manifest passt, nicht aber, dass eines von beiden authentisch ist: Das Manifest liegt auf demselben Ziel wie die Daten, wer also `Clients.jsonl.gz` umschreiben kann, kann auch die Zeile umschreiben, die dessen Hash festhält. `--manifest-key` schließt diese Lücke: Die Sicherung bildet einen HMAC über das Manifest, die Wiederherstellung prüft ihn, und der Schlüssel liegt an einem Ort, den der Schreibprozess der Sicherung nicht erreichen kann. **Die Wiederherstellung schlägt sicher fehl**: Ohne `--manifest-key` verweigert sie den Vorgang, statt nur zu warnen, und `--allow-unauthenticated-manifest` ist die ausdrückliche Ausnahme für Archive, die vor Einführung der Manifest-Signatur geschrieben wurden.

Ein Manifest hält `TablePrefix`, `Source` und `RequestedTables` fest, und seine Signatur deckt sie ab. Eine Version, die diese Eigenschaften nicht kennt, kann ein signiertes Manifest, das eine davon enthält, nicht authentifizieren: Aktualisieren Sie alles, was mit einem Manifestschlüssel wiederherstellt oder zusammenführt, vor oder zusammen mit dem, was sichert. Von früheren Versionen signierte Manifeste werden weiterhin verifiziert.

### Inkrementelle Sicherungen {#incremental-backups}

Übergeben Sie `--incremental`, um nur Entitäten zu sichern, die seit der letzten erfolgreichen Sicherung geändert wurden. Das Werkzeug filtert über die eingebaute Eigenschaft `Timestamp` von Azure Table Storage und hält den Höchststand in einer Datei `.lastbackup` im Ausgabeverzeichnis fest.

Existiert keine Datei `.lastbackup`, führt der erste inkrementelle Lauf eine vollständige Sicherung durch.

Jeder inkrementelle `Timestamp`-Filter zieht vor dem Filtern eine kleine Sicherheitsmarge ab (`BackupDefaults.WatermarkSkewMargin`, 5 Minuten). Die Watermark stammt aus der Uhr des Aufrufers, während die Zeitstempel der Zeilen vom Speicherdienst gesetzt werden. Eine Änderung, die innerhalb der Uhrenabweichung festgeschrieben wird, würde sonst von diesem und jedem späteren Lauf übersehen. Das erneute Lesen der Marge kostet ein paar doppelte Zeilen pro Lauf, die durch die Upsert-Semantik der Wiederherstellung dedupliziert werden.

### Standardtabellen {#default-tables}

Das Sicherungswerkzeug umfasst standardmäßig alle Authagonal-Tabellen (`BackupDefaults.Tables`):

`Users`, `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `Clients`, `Grants`, `GrantsBySubject`, `GrantsByExpiry`, `SigningKeys`, `SsoDomains`, `SamlProviders`, `OidcProviders`, `UpstreamRefreshTokens`, `UserProvisions`, `OwedCompensations`, `MfaCredentials`, `MfaChallenges`, `MfaWebAuthnIndex`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`, `ScimGroupRoleMappings`, `Roles`, `UserRoles`, `Scopes`, `BrandingSets`, `AgentProfiles`, `ProvisioningApps`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships`, `OrganizationEvents`

`OwedCompensations` hält die kompensierenden Löschungen, die eine fehlgeschlagene [Provisionierungs](provisioning#compensating-deletes-and-owed-deletes)-Transaktion einer nachgelagerten App noch schuldet.

`AgentProfiles`, `UserRoles` und `UpstreamRefreshTokens` gehören bewusst dazu: Ohne sie wäre ein wiederhergestelltes Deployment unbemerkt schwächer als das gesicherte (Agent-Clients verlieren ihre Obergrenze und ihre Zustimmungsprüfungen, Rollen sind definiert, aber niemand hat sie inne, Refresh Tokens von Upstream-Providern verschwinden).

Kurzlebige Tabellen (`SamlReplayCache`, `OidcStateStore`, `RevokedTokens`) sind standardmäßig ausgenommen, da ihre Einträge durch die Lebensdauer der Tokens begrenzt sind; nehmen Sie sie bei Bedarf ausdrücklich über `--tables` auf. Die Änderungsprotokoll-Tabelle `Tombstones` wird von der Sicherungs-Engine gesondert behandelt und sollte nicht aufgeführt werden.

### Signaturschlüssel sind standardmäßig ausgenommen {#signing-keys-are-excluded-by-default}

Die Tabelle `SigningKeys` steht in der Standardliste der Tabellen, wird aber **standardmäßig aus Sicherungen herausgefiltert** (`BackupOptions.IncludeSigningKeys`, Standard `false`; die CLI aktiviert es nie). Bei Hosts mit der lokalen (in der Tabelle gespeicherten) Schlüsselquelle enthält diese Tabelle den **privaten Schlüssel** für die JWT-Signatur, und ihn in eine Sicherungsdatei im Klartext zu schreiben, würde es jedem, der die Sicherung liest, ermöglichen, Tokens zu fälschen. Das gilt für **jeden** Host: Die JWT-Signatur wird nicht an Vault Transit delegiert, es gibt also keine Konfiguration, in der die Tabelle `SigningKeys` keinen privaten Schlüssel enthält.

> ⚠️ Aktivieren Sie `BackupOptions.IncludeSigningKeys` nur, wenn das Sicherungsziel selbst im Ruhezustand verschlüsselt und zugriffsbeschränkt ist. Dasselbe gilt für den Rest der Sicherung: Mit dem standardmäßigen **Klartext**-Secret-Provider enthalten Sicherungen auch Client-Secrets von Upstream-OIDC-Providern sowie TOTP-/MFA-Seeds im Klartext. Siehe [Konfiguration → Secret-Provider](configuration#secret-provider).

### `--tables` benennt Tabellen aus dem Sicherungsumfang
{: id="--tables-names-tables-from-the-backup-set"}

Nur Tabellen aus dem deklarierten Tabellenumfang (`BackupDefaults.Tables` oder `KnownTables` weiter unten) dürfen genannt werden. Eine Tabelle außerhalb davon wird von vornherein abgelehnt,
statt ein Archiv zu erzeugen, das die Wiederherstellung zurückweisen würde. Die Zulassungsliste der Wiederherstellung ist derselbe Umfang, ein Archiv,
das etwas anderes nennt, könnte also geschrieben, gehasht und signiert und danach nie wiederhergestellt werden. Kurzlebige Tabellen (Einträge
widerrufener Tokens, Zähler für Ratenbegrenzung) sind bewusst ausgenommen: Sie laufen von selbst ab, und veraltete Zeilen wiederherzustellen
bringt nichts.

## Wiederherstellung {#restore}

**Schalten Sie Registrierungen ab, während Sie in ein laufendes Deployment wiederherstellen.** Der E-Mail-Index und die Benutzerprofile werden aus getrennten Tabellen wiederhergestellt. Ein neuer Benutzer, dessen Adresse im Index auf einen Benutzer ohne Profil verweist, übernimmt die Adresse; eine Adresse, deren Benutzer noch nicht wiederhergestellt ist, kann also registriert werden. Sperren Sie `POST /api/auth/register` vor dem Server, bis die Wiederherstellung abgeschlossen ist, und pausieren Sie die anderen Wege, die Benutzer anlegen (SCIM-Bereitstellung, erste Anmeldung über einen Identitätsanbieter, die Admin-API).

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### Optionen {#options-1}

| Option | Beschreibung |
|---|---|
| `--connection-string <conn>` | Connection String für Azure Table Storage (oder Umgebungsvariable `STORAGE_CONNECTION_STRING` setzen) |
| `--input <dir>` | Sicherungsverzeichnis, aus dem wiederhergestellt wird |
| `--mode <mode>` | Wiederherstellungsmodus: `upsert` (Standard), `merge` oder `clean` |
| `--tables <t1,t2,...>` | Kommagetrennte Liste der wiederherzustellenden Tabellen (Standard: alle `.jsonl`-/`.jsonl.gz`-Dateien der Sicherung) |
| `--prefix <prefix>` | Präfix für Tabellennamen (für mandantenfähigen Speicher) |
| `--clean-env <env>` | Mit `--mode clean` nur die Zeilen dieser Umgebung löschen (PartitionKey-Präfix `<env>|`) |
| `--allow-clean-from-incremental` | `--mode clean` gegen eine inkrementelle Sicherung erlauben |
| `--allow-clean-all-envs` | `--mode clean` ohne `--clean-env` erlauben, wodurch die gesamte Tabelle geleert wird |
| `--encryption-key <base64>` | Der 32 Byte lange Schlüssel zur Schlüsselverschlüsselung, mit dem die Sicherung geschrieben wurde. Für ein verschlüsseltes Archiv erforderlich. Wird auch aus `BACKUP_ENCRYPTION_KEY` gelesen. |
| `--manifest-key <base64>` | Der HMAC-Schlüssel, mit dem die Sicherung signiert wurde. **Erforderlich**, sofern nicht `--allow-unauthenticated-manifest` angegeben ist. Wird auch aus `BACKUP_MANIFEST_KEY` gelesen. |
| `--allow-unauthenticated-manifest` | Ohne `--manifest-key` wiederherstellen und Hashes akzeptieren, die Beschädigung erkennen, Manipulation aber nicht |
| `--allow-unencrypted` | Mit `--encryption-key` eine Sicherung annehmen, die nicht verschlüsselt ist, oder die Klartext-Datei `_tombstones` einer älteren verschlüsselten Sicherung, die ohne `--manifest-key` wiederhergestellt wird (siehe [Tombstones abspielen](#tombstone-replay)). Nimmt in einer verschlüsselten Sicherung nie eine Klartext-Datendatei an |
| `--allow-unverified` | Eine Sicherung wiederherstellen, deren Manifest überhaupt keine Datei-Hashes enthält |
| `--dry-run` | Anzeigen, was wiederhergestellt und bereinigt würde, ohne zu schreiben oder zu löschen |

### Wiederherstellungsmodi {#restore-modes}

| Modus | Verhalten |
|---|---|
| `upsert` | Jede Entität einfügen oder ersetzen. Vorhandene Daten werden überschrieben. |
| `merge` | Einfügen oder zusammenführen. Vorhandene Eigenschaften, die nicht in der Sicherung stehen, bleiben erhalten, außer bei einer Zeile, die die Sicherung als gelöscht und dann neu angelegt verzeichnet; diese wird vollständig ersetzt: Eine Spalte, die nur im Ziel vorhanden ist, geht verloren. |
| `clean` | Alle vorhandenen Daten jeder Tabelle löschen, die die Sicherung erfasst hat, und dann wiederherstellen. |

Mit gzip komprimierte Sicherungsdateien (`.jsonl.gz`) werden automatisch erkannt und entpackt; zusätzliche Flags sind nicht nötig.

Eine Wiederherstellung setzt auch die Versionen der [Organisationsereignisse](organizations#organization-events) zusammen mit den übrigen Daten zurück. Jeder Konsument dieser Ereignisse muss daher seine gemerkten Versionsstände verwerfen und [den aktuellen Zustand neu einlesen](organizations#applying-events-in-a-consumer), bevor er weitere anwendet.

Eine Wiederherstellung im Modus `clean` bereinigt jede Tabelle, die das Manifest aufführt, einschließlich einer, die zum Sicherungszeitpunkt leer war und daher keine Datendatei hat, sowie jede Tabelle, für die die Sicherung eine Datendatei enthält; `--tables` begrenzt, welche. `SigningKeys` bleibt unangetastet, sofern `RestoreOptions.IncludeSigningKeys` nicht gesetzt ist. Eine Tabelle, die das Manifest nicht aufführt und für die die Sicherung keine Datendatei enthält, bleibt unangetastet: eine von einer neueren Version hinzugefügte, eine mit `--tables` aus der Sicherung ausgelassene oder eine, die beim Erstellen der Sicherung nicht existierte. Ebenso eine aufgeführte Tabelle außerhalb des Tabellenumfangs dieser Wiederherstellung (`KnownTables`), die keine Datendatei hat, mit einer Warnung; eine, die eine Datendatei hat, führt zur Ablehnung der gesamten Wiederherstellung, und `--tables` hebt das nicht auf. Die Wiederherstellung einer inkrementellen Sicherung mit `--allow-clean-from-incremental` bereinigt nur die Tabellen, für die sie Daten hat. Die bereinigten Tabellen werden ausgegeben (`RestoreResult.CleanedTables`), und mit `--dry-run` werden sie als `Would clean` ausgegeben, und nichts wird angefasst.

### Tombstones abspielen {#tombstone-replay}

Die Wiederherstellung wendet die Datei `_tombstones` der Sicherung an, die Löschungen jeder Tabelle nach ihren Zeilen: Jeder aufgezeichnete Schlüssel wird aus den wiederhergestellten Tabellen gelöscht (`RestoreOptions.ApplyTombstones`, Standard `true`). Die Löschungen einer inkrementellen Sicherung gehören ebenso zu ihrem Zustand wie ihre Upserts; sie zu überspringen, würde beim Wiederherstellen einer Folge aus vollständiger und inkrementellen Sicherungen gelöschte Zeilen wiederauferstehen lassen, auch solche, die nach DSGVO gelöscht wurden. Ein Schlüssel, der vor der Sicherung gelöscht und dann neu angelegt wurde, steht sowohl in den Datendateien als auch in der Tombstone-Datei; die Wiederherstellung behält ihn, nach derselben Zeitstempelregel, die ein Rollup anwendet (siehe [Rollups](#rollups)). Die Regel vergleicht den Zeitstempel der Zeile, wie er in den Datendateien dieser Sicherung verzeichnet ist, sodass die Tabelle des Schlüssels in der Sicherung enthalten sein muss. Die meisten Stores protokollieren eine Löschung kurz bevor sie sie ausführen. Eine Zeile, die zwischen beidem aktualisiert und von der Sicherung vor ihrer Löschung gelesen wird, hat einen späteren Zeitstempel als die Löschung; sie gilt daher als neu angelegt und wird wiederhergestellt, obwohl die Quelle sie nicht mehr hat. Das Wiederherstellen der nächsten inkrementellen Sicherung entfernt sie normalerweise. Das kann ausbleiben, wenn der Store auch seine Schreibvorgänge protokolliert (siehe [Inkrementelle Sicherungen über das Änderungsprotokoll](#change-log-driven-incrementals)), weil der Eintrag der Aktualisierung den der Löschung im Änderungsprotokoll ersetzen kann; und ein Rollup der Kette behält die Zeile bis zur nächsten vollständigen Sicherung. Die Wiederherstellung hält die gelöschten Schlüssel während des Laufs im Arbeitsspeicher, etwa 220 MB je Million Schlüssel. Vollständige Sicherungen haben keine Tombstone-Datei. Wenn Sie eine vollständige Sicherung gefolgt von inkrementellen wiederherstellen, wenden Sie diese von der ältesten an, damit eine spätere Neuanlage nach einer früheren Löschung landet. Der Hash der Tombstone-Datei wird wie bei den Datendateien gegen das Manifest geprüft, und in einer verschlüsselten Sicherung ist sie wie diese verschlüsselt.

Frühere Versionen haben die Tombstone-Datei einer verschlüsselten inkrementellen Sicherung im Klartext geschrieben. Eine solche Datei wird angenommen, wenn sie zum Hash im Manifest passt und das Manifest authentifiziert ist (`ManifestKey` angegeben und sein MAC geprüft), und wird als Warnung gemeldet (`RestoreOptions.OnWarning`, `MergeService.OnWarning`, `RollupService.OnWarning`; ohne Angabe auf der Standardfehlerausgabe). Ohne authentifiziertes Manifest beweist der Hash nichts, da jeder, der in das Sicherungsziel schreiben kann, beides umschreiben kann. Die Wiederherstellung lehnt dann ab, bevor sie irgendetwas ändert, es sei denn, `RestoreOptions.AllowUnencrypted` (`--allow-unencrypted`) ist gesetzt; in diesem Fall wendet sie die Datei mit einer Warnung an. Diese Option nimmt auch eine Sicherung an, die gar nicht verschlüsselt ist; setzen Sie sie daher nur für eine Sicherung, von der Sie wissen, dass sie alt ist. Das `AllowUnencrypted` einer Zusammenführung oder eines Rollups gilt nur für eine Eingabe, die gar nicht verschlüsselt ist, nicht für diese Datei: Geben Sie den Manifestschlüssel an oder erstellen Sie eine neue vollständige Sicherung. Eine Datendatei in einer verschlüsselten Sicherung wird nie im Klartext angenommen.

### Exakte Typerhaltung {#exact-type-round-trip}

Zeilen, die mit der Formatmarkierung `"@v"` geschrieben wurden, tragen explizite EDM-Typannotationen, sodass die Wiederherstellung die exakten ursprünglichen Spaltentypen rekonstruiert (`Int64`, `Guid`, `Binary`, `DateTime`, `Double`); eine Zeichenkette ohne Annotation wird als Zeichenkette wiederhergestellt. Ältere Sicherungsdateien ohne die Markierung greifen auf eine formbasierte Ableitung zurück, die nur beibehalten wird, damit alte Sicherungen wiederherstellbar bleiben (die Ableitung kann Zeichenkettenspalten, die wie GUIDs oder Datumswerte aussehen, falsch typisieren).

### Exit-Codes {#exit-codes}

| Code | Bedeutung |
|---|---|
| `0` | Erfolg |
| `1` | Fehler (fehlende Argumente, ungültige Eingabe) |
| `2` | Teilweiser Erfolg (bei einigen Entitäten traten Fehler auf) |

### Ein Host mit eigenen Tabellen: `KnownTables` {#a-host-with-its-own-tables-knowntables}

`BackupOptions.KnownTables` und `RestoreOptions.KnownTables` (beide `string[]?`, null bedeutet `BackupDefaults.Tables`) deklarieren den Umfang der Tabellen, die ein Archiv Ihres Deployments legitimerweise nennen darf. Ein Host, der eigene Daten neben denen von Authagonal speichert und beides als ein Archiv sichert, setzt ihn; andernfalls wird jede Sicherung, die diese Tabellen nennt, von vornherein abgelehnt (`BackupService.cs:48`), und jede Wiederherstellung weist das Archiv zurück (`RestoreService.cs:17,167`).

- Der Host deklariert den Umfang im Voraus. Er wird nie aus dem Archiv abgeleitet, und genau darum geht es: Ein Archiv darf nicht bestimmen, welche Tabellen eine Wiederherstellung schreibt.
- Übergeben Sie beiden Optionen **denselben** Umfang. Eine mit einem größeren Umfang erstellte Sicherung lässt sich nur über eine Wiederherstellung einspielen, die denselben Umfang deklariert.

### Eine vollständige Sicherung und ihre inkrementellen Sicherungen wiederherstellen {#restoring-a-full-backup-and-its-incrementals}

Ein Wiederherstellungslauf nimmt eine Sicherung. Für die Reihenfolge getrennter Läufe sind Sie selbst verantwortlich: zuerst die vollständige Sicherung, dann jede inkrementelle danach, die älteste zuerst. Eine Wiederherstellung kann nicht erkennen, dass ein Lauf ausgelassen, wiederholt oder in falscher Reihenfolge ausgeführt wurde, und nichts kann erkennen, dass die letzte inkrementelle Sicherung fehlt. Um eine Kette prüfen zu lassen, führen Sie sie zuerst zusammen und stellen Sie die zusammengeführte Sicherung wieder her (siehe [Was eine Zusammenführung prüft](#what-a-merge-checks)). Eine Wiederherstellung warnt jedoch (`RestoreOptions.OnWarning`; ohne Angabe auf der Standardfehlerausgabe), wenn das Manifest eine andere ID nennt als die, unter der es gelesen wurde, wie bei einem kopierten oder umbenannten Sicherungsverzeichnis, und lehnt die Sicherung deswegen nicht ab. Das Wiederherstellungstool entnimmt die ID dem letzten Teil von `--input`; ein Link wie `latest` oder ein unter anderem Namen eingehängtes Volume löst diese Warnung daher auch bei einer einwandfreien Sicherung aus.

## Die Bibliothek verwenden {#using-the-library}

Das NuGet-Paket `Authagonal.Backup` stellt dieselben Operationen programmatisch bereit, für Hintergrunddienste oder eigene Orchestrierung:

| Typ | Zweck |
|---|---|
| `BackupService` | Führt eine vollständige oder inkrementelle Sicherung gegen einen `TableServiceClient` aus und schreibt in ein `IBackupTarget` |
| `RestoreService` | Prüft die Hashes und schreibt eine Sicherung zurück in Table Storage |
| `MergeService` | Führt eine vollständige Sicherung plus inkrementelle (samt ihrer Tombstones) als Datenstrom zu einer Sicht des aktuellen Zustands zusammen |
| `RollupService` | Fasst inkrementelle Sicherungen zu einer neuen vollständigen Sicherung zusammen und löscht optional die Eingaben |
| `BackupOptions` / `RestoreOptions` | Konfiguration pro Lauf |
| `BackupDefaults` | Standardliste der Tabellen und Voreinstellungen für das Änderungsprotokoll |
| `IBackupSource` / `IBackupTarget` | Speicherabstraktionen; `FileSystemBackupSource` / `FileSystemBackupTarget` sind die eingebauten Implementierungen. Implementieren Sie `IBackupTarget`, um in Blob Storage oder anderswohin zu schreiben. |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### Inkrementelle Sicherungen über das Änderungsprotokoll {#change-log-driven-incrementals}

Azure Table Storage indiziert nur `PartitionKey` und `RowKey`, sodass eine auf `Timestamp` gefilterte inkrementelle Sicherung dennoch jede Tabelle vollständig scannt. Um das zu vermeiden, zeichnen die Stores von Authagonal jede Änderung über den Erweiterungspunkt `IChangeWriter` (`Authagonal.Core`) in einem Änderungsprotokoll auf; für Azure implementiert ihn `TableChangeWriter` (`Authagonal.AzureProvider`). Es handelt sich um eine physische Tabelle, die weiterhin `Tombstones` heißt: PK = der logische Tabellenname, RK = `"{pk}|{rk}"`, eine Spalte `Op` mit `"U"` (Upsert) oder `"D"` (Löschung) und maßgebliche Spalten `OrigPK`/`OrigRK` (ein `|` im ursprünglichen PartitionKey macht das Aufteilen des zusammengesetzten RowKey mehrdeutig; der Sicherungsleser vertraut daher den Spalten und greift nur bei älteren Zeilen auf das Aufteilen zurück). Jeder Schlüssel hat genau eine Zeile (Upsert mit Ersetzen), sodass die letzte Operation innerhalb eines Sicherungsfensters gewinnt.

Bei aktiviertem Änderungsprotokoll zählt eine inkrementelle Sicherung die Einträge mit `Op = "U"` einer Tabelle seit der Watermark auf und liest jede aktuelle Zeile gezielt, statt die Tabelle zu scannen. Die Funktion ist **optional und standardmäßig deaktiviert**: Ist `BackupOptions.ChangeLoggedTables` null oder leer, bleibt jede Tabelle beim Scan, der Mechanismus wird also wirkungslos ausgeliefert, bis er bewusst umgeschaltet wird (ein Deployment kann so nicht stillschweigend Zeilen verpassen, die von Code ohne Protokollierung geändert wurden). Zwei Voreinstellungen:

| Voreinstellung | Inhalt |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | Die Tabellen, deren Schreibvorgänge vollständig im Änderungsprotokoll erfasst werden: `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `ScimGroupRoleMappings`, `ProvisioningApps`, `OwedCompensations`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | Derselbe Umfang plus `Users`. Schreibvorgänge zum Anmeldestatus von Benutzern werden bewusst nicht erfasst (heißer Pfad, geringer Nutzen), daher ist diese Voreinstellung **nur sicher, wenn Sie zusätzlich den unten beschriebenen absichernden vollständigen Scan ausführen** |

Die Eigenschaft `ChangeLogTables` des Manifests listet auf, welche Tabellen ein Lauf über das Änderungsprotokoll gelesen hat; null oder leer bedeutet, dass der Lauf vollständige Abdeckung durch einen Scan hatte (eine vollständige Sicherung, eine einfache inkrementelle Sicherung per Scan oder ein absichernder Scan).

### Absichernder vollständiger Scan {#full-scan-backstop}

Weil die Erfassung im Änderungsprotokoll Schreibvorgänge verpassen kann (Felder zum Anmeldestatus, Schreibvorgänge außerhalb der Stores, Pods, die während eines Deployments noch Code ohne Protokollierung ausführen), kombinieren Sie inkrementelle Sicherungen über das Änderungsprotokoll mit einem regelmäßigen vollständigen erneuten Scan. Setzen Sie `BackupOptions.WatermarkOverride` auf den Zeitstempel des letzten Scans mit vollständiger Abdeckung und lassen Sie `ChangeLoggedTables` für diesen Lauf ungesetzt: Die inkrementelle Sicherung filtert dann über `Timestamp` das gesamte Fenster seit diesem Scan und erfasst alles, was das Änderungsprotokoll nie aufgezeichnet hat. Ein täglicher absichernder Scan neben stündlichen inkrementellen Sicherungen über das Änderungsprotokoll ist ein sinnvoller Rhythmus. Löschungen sind die einzige Art von Änderung ohne Selbstheilung (ein Scan aktueller Zeilen kann eine Zeile, die nicht mehr existiert, nicht sehen); deshalb schreiben die Stores den Lösch-Tombstone **bevor** sie die Datenzeile löschen.

**Ein absichernder Scan ersetzt die inkrementellen Sicherungen davor nicht.** Ist das Änderungsprotokoll bereinigt worden, lassen Sie keine davon aus der Kette weg, weder wegen der Löschungen noch wegen des Anmeldestatus. Ein absichernder Scan liest die Zeilen, die beim Lauf vorhanden sind: Von früheren Löschungen enthält er daher nur die, deren Einträge noch im Änderungsprotokoll stehen, und vom früheren Anmeldestatus nur, was seit seiner Watermark geschrieben wurde. Reicht der Scan weit genug zurück, nimmt eine Zusammenführung ihn ohne die inkrementelle Sicherung davor an, und eine vor der Bereinigung gelöschte Zeile kehrt zurück.

Alle inkrementellen Filter, einschließlich des absichernden Scans, ziehen `BackupDefaults.WatermarkSkewMargin` (5 Minuten) von der Watermark ab; Aufrufer, die das Änderungsprotokoll nach einer Sicherung bereinigen, müssen die Bereinigung um dieselbe Marge begrenzen, sonst löschen sie Zeilen, die der nächste Lauf noch benötigt.

### Rollups {#rollups}

`RollupService.RollupAsync` führt eine vollständige Sicherung und ihre inkrementellen Sicherungen zu einer neuen vollständigen Sicherung zusammen; `RollupAndCleanAsync` löscht anschließend zusätzlich die Eingaben. Der optionale Parameter `newBackupId` benennt das Ergebnis (null leitet eine ID aus dem Zeitstempel ab); ein gesondert aufbewahrter Snapshot (zum Beispiel ein wöchentliches Rollup) muss hier seine ID übergeben, da die ID-basierte Aufbewahrung physische Sicherungs-IDs auflistet, nicht Manifeste.

Ein Rollup, dem eine Sicherungs-ID ohne Manifest und ohne Dateien übergeben wird, ob vollständig oder inkrementell, wird als nicht gefunden abgelehnt, bevor irgendetwas geschrieben oder gelöscht wird. Eines, dem eine inkrementelle Sicherung als vollständige übergeben wird, wird auf dieselbe Weise abgelehnt.

Ein Rollup lehnt eine Datei, die sein Manifest nicht aufführt, wie die Wiederherstellung ab, bevor es irgendetwas schreibt. Das gilt für eine Datendatei, wenn das Manifest Datei-Hashes verzeichnet, eine Sicherung verzeichnet, die nichts erfasst hat, oder unter einem `manifestKey` geprüft wurde, und für eine Datei `_tombstones` nur unter einem `manifestKey`: Ältere inkrementelle Sicherungen haben für sie keinen Hash verzeichnet. Eine Datendatei ist das, was die Wiederherstellung dafür hält: jede Datei, die nicht mit `_` beginnt und einen Namen vor ihrer Erweiterung hat, sodass eine verirrte `README.md` oder `Users.jsonl.bak` abgelehnt wird. Eine Sicherung ohne Hashes und ohne `manifestKey` darf nicht aufgeführte Datendateien enthalten, aber jede muss für eine Tabelle des Sicherungsumfangs oder eines Quellmanifests `{table}.jsonl` oder `{table}.jsonl.gz` heißen. Sind für eine Tabelle beide vorhanden, liest ein Rollup nur die `.jsonl.gz`.

Beim Zusammenführen und beim Wiederherstellen einer inkrementellen Sicherung werden Tombstones unter Beachtung der zeitlichen Reihenfolge angewandt: Eine Löschung entfernt eine erfasste Zeile nur, wenn deren `Timestamp` nicht nach dem `DeletedAt` des Tombstones liegt (gleiche Zeitstempel löschen). Ein Schlüssel, der früh im Fenster gelöscht und später neu angelegt wurde, hat sowohl einen Tombstone als auch eine aktuelle Erfassung, und die neu angelegte Zeile übersteht das Rollup. Ältere Tombstones ohne `DeletedAt` löschen bedingungslos.

### Was eine Zusammenführung prüft {#what-a-merge-checks}

`MergeService` und `RollupService` nehmen eine vollständige Sicherung und dann ihre inkrementellen Sicherungen. Bevor irgendetwas geschrieben wird, prüfen sie die Manifeste:

- jede Eingabe hat ein Manifest, das die ID nennt, unter der es gelesen wurde, und keine ID ist zweimal aufgeführt;
- die erste Eingabe ist eine vollständige Sicherung und jede weitere eine inkrementelle;
- jede Eingabe wurde mit demselben Tabellenpräfix erstellt, sofern die Manifeste es festhalten. Von früheren Versionen geschriebene Archive tun das nicht: Bei ihnen warnt eine Zusammenführung, wenn die inkrementellen Sicherungen in `ParentBackupId` unterschiedliche vollständige Sicherungen nennen;
- jede Eingabe wurde aus demselben Speicherkonto und über dieselbe Adresse gelesen, sofern die Manifeste das festhalten (`Source`, ein Digest aus dem Konto-Endpunkt und dem Tabellenpräfix; eine zusammengeführte Sicherung übernimmt den ihrer vollständigen). Schema, Standardport, Groß- und Kleinschreibung und ein SAS-Token machen keinen Unterschied. Ein umgezogenes oder inzwischen unter einer anderen Adresse erreichbares Konto braucht eine neue vollständige Sicherung;
- jede inkrementelle Sicherung deckt jede Tabelle ab, die die vollständige Sicherung aufführt, und jede, von der eine inkrementelle Sicherung vor ihr Zeilen enthält. Eine mit enger gefasstem `Tables` erstellte sagt nichts über die Änderungen an den übrigen Tabellen. Eine Tabelle, die seither aus dem Speicher gelöscht wurde, fehlt auf dieselbe Weise, weil ein Lauf eine nicht vorhandene Tabelle auslässt: Erstellen Sie eine neue vollständige Sicherung. Bei einer Tabelle mit Änderungsprotokoll (siehe [Inkrementelle Sicherungen über das Änderungsprotokoll](#change-log-driven-incrementals)) ist das anders: Eine inkrementelle Sicherung führt eine gelöschte weiterhin ohne Zeilen auf und wird nicht abgelehnt. Ebenso wenig eine Tabelle, die zwischen zwei Sicherungen gelöscht und neu angelegt wurde. In beiden Fällen bleiben die alten Zeilen in der Zusammenführung: Erstellen Sie eine neue vollständige Sicherung;
- von keiner inkrementellen Sicherung wurde eine Tabelle zum Lesen angefordert, die für die vollständige Sicherung nicht angefordert war, und bei keiner fehlt eine, die für diese angefordert war. Ein Lauf hält die ihm übergebene Liste in `RequestedTables` fest, ob die jeweilige Tabelle existiert oder nicht, mit `SigningKeys` nur, wenn `IncludeSigningKeys` eingeschaltet ist. Die vollständige Sicherung enthält von einer nicht angeforderten Tabelle nichts, sodass Zeilen fehlen würden, die schon da waren, bevor die Änderungen der inkrementellen Sicherung beginnen. Eine inkrementelle Sicherung, für die weniger Tabellen angefordert waren, wird ebenfalls abgelehnt, weil sie an die Stelle einer fehlenden dieser Kette treten kann. Damit gehört sie noch nicht zu einer anderen Kette: `IncludeSigningKeys` ist nicht Teil des Watermark-Geltungsbereichs, sodass nach dem Ausschalten die nächste inkrementelle Sicherung dieselbe Watermark fortführt. Erstellen Sie eine neue vollständige Sicherung und lassen Sie eine solche inkrementelle Sicherung nur dann aus der Liste weg, wenn sie zu einer Kette mit eigener vollständiger Sicherung gehört. Andernfalls beginnt die nächste inkrementelle Sicherung bei ihrer Watermark: Ist diese aufgeführt, lehnt die Zusammenführung sie wegen der Lücke ab, und gibt es keine, zeigt nichts in den Manifesten, dass Änderungen fehlen. Zeitpläne, die sich nur in `IncludeSigningKeys` unterscheiden, teilen sich eine Watermark; halten Sie sie daher in getrennten Verzeichnissen. Eine Tabelle, die für beide angefordert und erst nach der vollständigen Sicherung angelegt wurde, ist zulässig;
- keine Eingabe führt eine Tabelle auf, die eine frühere in anderer Groß- und Kleinschreibung hat (`users` nach `Users`): Eine Zusammenführung würde sie als zwei Tabellen behandeln, und eine unter der einen verzeichnete Löschung würde die unter der anderen gehaltenen Zeilen womöglich nicht erreichen. Erstellen Sie eine neue vollständige Sicherung und behalten Sie die Schreibweise in `--tables` bei jedem Lauf gleich;
- die inkrementellen Sicherungen sind nach `BackupTimestamp` aufgeführt, die älteste zuerst;
- jede inkrementelle Sicherung hält eine `Watermark` fest, also wie weit ihre Änderungen zurückreichen, und dazwischen fehlt nichts: Sie ist nicht später als der `BackupTimestamp` der vorhergehenden (früher ist normal, etwa bei einem absichernden Scan);
- die erste inkrementelle Sicherung wurde nicht vor dem Datenstand der vollständigen Sicherung erstellt und lässt danach keine Lücke.

Eine abweichende `ParentBackupId` führt nicht zur Ablehnung, weil ein Rollup nicht ändert, was spätere inkrementelle Sicherungen nennen, und weil eine inkrementelle Sicherung, die startet, während eine vollständige Sicherung läuft, die vollständige davor nennt. Eine von einer früheren Version erstellte Sicherung hält keine `Source` fest und wird nicht verglichen, sodass eine Kette solcher Sicherungen nicht von einer mit demselben Präfix aus einem anderen Speicherkonto unterschieden wird: Bewahren Sie sie in getrennten Speichern und mit getrennten Manifestschlüsseln auf. Eine fehlende letzte inkrementelle Sicherung lässt sich nicht erkennen.

Die Prüfungen auf Reihenfolge und Lücken vergleichen den Zeitraum, den jede Sicherung abdeckt, nicht das, was sie gelesen hat. Überschneiden sich zwei Läufe oder schlägt ein Lauf fehl, nachdem er sein Manifest geschrieben hat, können zwei Sicherungen denselben Zeitraum abdecken, und der Verlust einer davon kann unbemerkt bleiben. War die verlorene der einzige vollständige Scan von `Users` für diesen Zeitraum und hat die andere `Users` aus dem Änderungsprotokoll gelesen, fehlt ohne Warnung der damals geschriebene Anmeldestatus, den ein Lauf über das Änderungsprotokoll nicht enthält (siehe [Absichernder vollständiger Scan](#full-scan-backstop)). Lassen Sie Läufe einer Kette sich nicht überschneiden, und geben Sie jedem Zeitplan ein eigenes Verzeichnis oder Tabellenpräfix.

Hält die vollständige Sicherung `RequestedTables` fest, lässt sich eine inkrementelle Sicherung, die nach einer Änderung der Tabellenmenge erstellt wurde, nicht mit ihr zusammenführen: nach einem Upgrade, das eine Tabelle zur Standardliste hinzufügt, nachdem eine Tabelle in `Tables` hinzugefügt oder daraus entfernt wurde, oder nachdem `IncludeSigningKeys` ein- oder ausgeschaltet wurde. Erstellen Sie eine neue vollständige Sicherung. Beim Dateisystemziel beginnt eine `Tables`-Liste, mit der dort noch kein Lauf stattfand, normalerweise von selbst eine neue vollständige Sicherung, da die Watermark je Tabellenpräfix und Liste geführt wird. Das gilt nicht, wenn das Verzeichnis eine `.lastbackup` ohne Geltungsbereich enthält, geschrieben von Läufen ohne Tabellenpräfix und ohne Liste: Ein Lauf ohne eigene Watermark greift auf sie zurück, ob der Host ein Tabellenpräfix hat oder nicht, und erstellt eine inkrementelle Sicherung. Eine inkrementelle Sicherung mit weniger Tabellen als ihre vollständige entsteht stattdessen, wenn `IncludeSigningKeys` ausgeschaltet wird, wenn ein Host nach Läufen mit der Standardliste eine `Tables`-Liste erhält und dieser Rückgriff greift, wenn eine Tabelle aus der Standardliste entfällt, bei einem Ziel, das den Watermark-Geltungsbereich ignoriert, oder durch `WatermarkOverride`. Eine von einer früheren Version erstellte vollständige Sicherung hält keine Liste fest: Mit ihr wird eine inkrementelle Sicherung mit mehr Tabellen unter einer Warnung zusammengeführt, und eine, der eine von der vollständigen Sicherung aufgeführte Tabelle fehlt, wird weiterhin abgelehnt. `BackupService` warnt über `OnWarning`, wenn eine inkrementelle Sicherung eine Tabelle liest, die für die vorangehende vollständige Sicherung nicht angefordert war, oder eine nicht liest, die für diese angefordert war (oder, wenn diese keine Liste festhält, eine, die sie enthält), sodass eine neue vollständige Sicherung erstellt werden kann, bevor eine Zusammenführung die beiden ablehnt. Er tut das, sofern er deren Manifest lesen kann: über `ChainSource` oder über das Ziel, falls dieses auch eine Quelle ist. Das Sicherungstool tut das. Hat ein Rollup diese vollständige Sicherung gelöscht, warnt er nur, wenn dort keine vollständige Sicherung passt, wobei die mit demselben Tabellenpräfix und Speicherkonto zählen und die, die keines von beiden festhalten, wie frühere Versionen sie geschrieben haben. Die Warnung nennt eine vollständige Sicherung nur dann beim Namen, wenn diese das Tabellenpräfix und das Speicherkonto des Laufs festhält. Ein Verzeichnis kann Sicherungen anderer Hosts enthalten; für jede andere vollständige Sicherung nennt sie daher keinen Namen und sagt, warum. Eine vollständige Sicherung mit Liste passt, wenn für sie dieselben Tabellen angefordert waren. Eine ohne Liste passt, wenn sie nichts enthält, was die inkrementelle Sicherung nicht liest, und ihre Daten nicht vor dem Zeitpunkt enden, zu dem die vorangehende Sicherung erstellt wurde. Eine solche kann zu einer anderen Kette gehören und von einer früheren Version stammen; dann wird nichts gemeldet, obwohl eine Zusammenführung die inkrementelle Sicherung mit ihrer eigenen vollständigen ablehnt.

Eine zusammengeführte oder per Rollup erzeugte Sicherung übernimmt die `RequestedTables` ihrer vollständigen Sicherung, nicht das, was für ihre inkrementellen angefordert war. Von früheren Versionen erstellte Sicherungen halten keine Liste fest, und eine Kette, in der sie bei irgendeiner Eingabe fehlt, wird mit einer Warnung zusammengeführt. Hat die vollständige Sicherung die Liste, wird weiterhin jede inkrementelle auf zusätzliche Tabellen geprüft, anhand ihrer eigenen Liste oder andernfalls anhand der aufgeführten Tabellen, auf fehlende nur, wenn sie selbst eine Liste festhält. Hat sie keine, wird deswegen nichts abgelehnt, denn eine nicht aufgeführte Tabelle hat vielleicht einfach noch nicht existiert. Wovor eine Zusammenführung oder ein Rollup gewarnt hat, wird im Ergebnis nicht festgehalten: Ein Rollup, das beim Erstellen gewarnt hat, sagt nichts, wenn es später allein zusammengeführt oder wiederhergestellt wird. Lesen Sie seine Warnungen deshalb beim Erstellen.

Die `Watermark` ist nur für die Tabellen gesichert, die die vollständige Sicherung aufführt. Bei einer, die erstmals nach der vollständigen Sicherung auftaucht, könnte eine inkrementelle Sicherung, für die sie nicht angefordert war, an die Stelle einer fehlenden treten, für die sie angefordert war; der Vergleich der angeforderten Tabellen verhindert das nur, wenn sowohl die vollständige als auch die inkrementelle Sicherung eine Liste festhalten.

Zwei Arten von Eingaben werden abgelehnt und können aus der Liste weggelassen werden. Eine Sicherung ohne Manifest wurde nicht abgeschlossen: Das Manifest wird zuletzt geschrieben, und die Watermark wird erst danach verschoben, sodass die nächste inkrementelle Sicherung dasselbe Fenster abdeckt. Ein Host, der seine Liste aus den IDs im Speicher bildet, muss diese überspringen, sonst wird jedes spätere Rollup abgelehnt. Und eine inkrementelle Sicherung, die kurz vor der vollständigen Sicherung gestartet ist, hinter der sie aufgeführt ist: Die vollständige und die nächste inkrementelle enthalten alles, was sie enthält. IDs sind sekundengenau und sortieren die vollständige zuerst ein; das passiert also, wenn beide für denselben Zeitpunkt geplant sind. Für ein Rollup gilt das nicht: Eine inkrementelle Sicherung, die als älter als dessen Daten abgelehnt wird, kann Änderungen enthalten, die dem Rollup fehlen.

Eine vollständige Sicherung, die zwischen zwei inkrementellen erstellt wurde, verschiebt die Watermark, sodass eine Kette nicht über sie hinausreichen kann: Was sich zwischen der letzten inkrementellen Sicherung vor dieser vollständigen und der vollständigen selbst geändert hat, steht in keiner inkrementellen Sicherung. Beginnen Sie die nächste Zusammenführung bei der neueren vollständigen Sicherung.

Eine zusammengeführte oder per Rollup erzeugte Sicherung hält in `Watermark` fest, wo ihre Daten enden. Rollups früherer Versionen haben das nicht getan: Bei einem solchen wird angenommen, dass es Daten bis zu dem Zeitpunkt enthält, zu dem es geschrieben wurde. Eine davor erstellte inkrementelle Sicherung wird daher abgelehnt, und eine, die zwischen der letzten Eingabe des Rollups und diesem Zeitpunkt fehlt, wird nicht erkannt.

Für eine Kette, die Sie von Hand geprüft haben, behält `AllowUncheckedChain` (auf beiden Diensten, standardmäßig aus) nur die erste dieser Prüfungen und die Ablehnung einer als vollständige Sicherung übergebenen inkrementellen Sicherung bei und meldet jede Verwendung über `OnWarning`. Damit entfallen die Prüfungen der Modi der Eingaben, des Tabellenpräfixes, von `Source`, der abgedeckten und angeforderten Tabellen, der Groß- und Kleinschreibung der Tabellennamen, der Reihenfolge und der Lücken. Die Ablehnung einer unverschlüsselten Eingabe entfällt damit nicht.

Die Prüfungen sind nur so gut wie die Manifeste. Übergeben Sie den Manifestschlüssel (`manifestKey`; `MergeToCallbackAsync` hat eine Überladung, die ihn annimmt), damit jedes zuerst authentifiziert wird; ohne ihn wird ein Manifest so genommen, wie es vorgefunden wird.

Mit einem `encryptionKey` muss jede Eingabe verschlüsselt sein. Eine, deren Manifest keinen Inhaltsschlüssel festhält, wird abgelehnt, bevor irgendetwas geschrieben oder gelöscht wird, so wie eine Wiederherstellung sie ablehnt. Für Archive, die älter sind als die Sicherungsverschlüsselung, setzen Sie `AllowUnencrypted` (auf beiden Diensten, standardmäßig aus): Jede solche Eingabe wird über `OnWarning` gemeldet, und das Geschriebene ist verschlüsselt. Ein Rollup, dessen Eingaben in die Zeit vor dem Einschalten der Verschlüsselung zurückreichen, braucht diese Einstellung.

Eine Zusammenführung oder ein Rollup überschreibt keine ihrer Eingaben: Eine Ausgabe-ID, die ohne Beachtung der Groß- und Kleinschreibung der ID einer Eingabe gleicht, wird abgelehnt, bevor irgendetwas geschrieben wird, ob sie als `newBackupId` übergeben oder aus der Zeit abgeleitet wurde (`RollupService` wartet auf die nächste Sekunde, statt die ID einer Eingabe abzuleiten). Eine bereits unter der Ausgabe-ID vorhandene Sicherung, die keine Eingabe ist, wird weiterhin überschrieben: Gleichnamige Dateien werden ersetzt, und jede andere Datei bleibt, wo sie ist, ohne im neuen Manifest aufgeführt zu sein.

`RollupAndCleanAsync` löscht die Eingaben erst, nachdem die neue Sicherung zurückgelesen und mit ihrem Manifest abgeglichen wurde: die Datei-Hashes, keine nicht aufgeführte Daten- oder Tombstone-Datei und, wenn ein Manifestschlüssel angegeben ist, der MAC. Gelesen wird über die Quelle; ist das Ziel ein anderer Speicher, setzen Sie `RollupService.VerifySource` auf eine Quelle darüber.

## Docker {#docker}

Das Sicherungswerkzeug bringt ein Dockerfile mit (`tools/Authagonal.Backup/Dockerfile`), um es in CI oder ohne installiertes .NET SDK auszuführen:

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

Für das Wiederherstellungswerkzeug gibt es kein Image; führen Sie es mit dem .NET SDK aus (`dotnet run --project tools/Authagonal.Restore`).

## Sicherungen zeitlich planen {#scheduling-backups}

Für den produktiven Einsatz führen Sie das Sicherungswerkzeug zeitgesteuert aus (z. B. täglich vollständig + stündlich inkrementell):

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

Hosts, die die Bibliothek einbetten, führen typischerweise stündliche inkrementelle Sicherungen mit aktiviertem Änderungsprotokoll, einen täglichen absichernden vollständigen Scan und regelmäßige Rollups aus, um die Kette inkrementeller Sicherungen zu begrenzen.

Den Entwurf hinter diesen Sicherungen beschreibt [Sicherung von Azure Table Storage: Ein praktischer Ansatz](whitepaper-table-storage-backup).

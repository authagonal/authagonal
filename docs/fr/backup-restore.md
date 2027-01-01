---
layout: default
title: Sauvegarde et restauration
locale: fr
---

# Sauvegarde et restauration

Authagonal fournit deux outils en ligne de commande pour sauvegarder et restaurer les données d'Azure Table Storage. Ce sont deux applications console .NET situées dans le répertoire `tools/`, et toutes deux sont de fines surcouches du paquet NuGet `Authagonal.Backup`. Les hôtes qui ont besoin de sauvegardes planifiées, multi-locataires ou ailleurs que sur un système de fichiers peuvent utiliser directement la bibliothèque (voir [Utiliser la bibliothèque](#using-the-library)).

## Sauvegarde {#backup}

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### Options {#options}

| Option | Description |
|---|---|
| `--connection-string <conn>` | Chaîne de connexion Azure Table Storage (ou définissez la variable d'environnement `STORAGE_CONNECTION_STRING`) |
| `--output <dir>` | Répertoire de sortie (par défaut : `./backups`) |
| `--incremental` | Ne sauvegarder que les entités modifiées depuis la dernière sauvegarde |
| `--tables <t1,t2,...>` | Liste de tables séparées par des virgules (par défaut : toutes les tables Authagonal) |
| `--prefix <prefix>` | Préfixe des noms de table (pour un stockage multi-locataire) |
| `--gzip` | Compresser les fichiers de sauvegarde avec gzip (`.jsonl.gz`) |
| `--encryption-key <base64>` | Clé de chiffrement de clés AES-256 de 32 octets. Chiffre chaque fichier de données ainsi que le fichier `_tombstones`. Conservez-la **en dehors** de la cible de sauvegarde. Lit aussi `BACKUP_ENCRYPTION_KEY` (à privilégier ; voir ci-dessous). |
| `--manifest-key <base64>` | Clé HMAC d'au moins 32 octets. Signe le manifeste afin que la restauration puisse prouver que les hachages enregistrés n'ont pas été réécrits en même temps que les fichiers. Conservez-la **en dehors** de la cible de sauvegarde. Lit aussi `BACKUP_MANIFEST_KEY` (à privilégier ; voir ci-dessous). |
| `--dry-run` | Afficher ce qui serait sauvegardé, sans rien écrire |

Les deux outils vérifient toute la ligne de commande avant de se connecter à quoi que ce soit. Un argument qu'ils ne connaissent pas, une option sans sa valeur ou une valeur qu'ils ne savent pas lire (un commutateur auquel on donne autre chose que `true` ou `false`, un `--mode` inconnu) est signalé et l'outil se termine avec le code `1`. Un commutateur seul signifie `true`, `--DryRun` est identique à `--dry-run`, les noms et les valeurs des commutateurs et des modes ne tiennent pas compte de la casse, `--name=value` fonctionne aussi bien que `--name value`, et `--help` liste les options.

### Format de sortie {#output-format}

Chaque sauvegarde crée un répertoire horodaté :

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

Avec `--prefix`, les sauvegardes sont imbriquées un niveau plus bas, sous le préfixe : `backups/acmecorp/20260329-120000/`.
C'est ce qui évite que les sauvegardes complètes de deux locataires, écrites dans le même répertoire `--output` au cours de la même
seconde, n'entrent en collision. L'identifiant de sauvegarde lui-même reste un simple horodatage `yyyyMMdd-HHmmss[-incr]` d'une
résolution d'une seconde, sans préfixe ; sans cette imbrication, deux préfixes sauvegardés au cours de la
même seconde recevraient donc le même identifiant, et par conséquent le même répertoire. Faites pointer `--input` vers le
répertoire imbriqué pour restaurer à partir de celui-ci (`--input backups/acmecorp/20260329-120000`) ; les exécutions sans préfixe ne
sont pas concernées et conservent la structure à plat présentée ci-dessus.

Chaque fichier `.jsonl` contient un objet JSON par ligne (un par entité de table). Avec `--gzip`, les fichiers sont compressés au format `.jsonl.gz`. Le fichier `_manifest.json` enregistre l'identifiant de la sauvegarde, l'horodatage, le mode (`full` ou `incremental`), la compression, le point de reprise incrémental, le nombre d'entités par table, le nombre de marqueurs de suppression, les tables éventuellement lues via le journal des modifications (`ChangeLogTables` ; null signifie une couverture complète par balayage), ainsi que les hachages SHA-256 des fichiers pour la vérification d'intégrité.

Les sauvegardes incrémentales écrivent aussi un fichier `_tombstones.jsonl(.gz)` qui enregistre les suppressions intervenues depuis le point de reprise : une ligne par ligne supprimée, avec `Table`, `PartitionKey`, `RowKey` et `DeletedAt`. La restauration les rejoue afin que les lignes supprimées ne réapparaissent pas (voir [Rejeu des marqueurs de suppression](#tombstone-replay)).

Les valeurs des entités font l'aller-retour à l'identique : chaque ligne sauvegardée porte un marqueur de format `"@v"` et une annotation explicite `"{column}@odata.type"` (`Edm.Guid`, `Edm.DateTime`, `Edm.Binary`, `Edm.Int64`, `Edm.Double`) pour chaque colonne que JSON ne peut pas représenter sans ambiguïté : la restauration réécrit donc les types d'origine plutôt que des valeurs converties en chaînes ou dont le type a été redéduit.

### Vérification d'intégrité {#integrity-verification}

Chaque manifeste de sauvegarde comporte un dictionnaire `FileHashes` qui associe chaque nom de fichier à son hachage SHA-256. La restauration vérifie toute la sauvegarde avant de modifier quoi que ce soit : chaque fichier concerné, fichier de marqueurs de suppression compris, est copié dans un fichier temporaire, comparé à son hachage enregistré, déchiffré, décompressé et analysé ligne par ligne, puis les lignes sont écrites à partir de ces mêmes copies, de sorte que les octets vérifiés sont bien ceux qui sont écrits. Un fichier qui échoue à l'une de ces étapes, un fichier de données absent du manifeste ou un fichier listé dans le manifeste mais absent du stockage fait refuser la restauration sans que la cible soit touchée, et le message nomme le fichier. `--dry-run` exécute les mêmes vérifications. Les sauvegardes écrites avant l'existence du hachage d'intégrité (sans `FileHashes`) ne peuvent pas être vérifiées et sont refusées, sauf avec `--allow-unverified`. Une sauvegarde qui n'a rien capturé (toutes les tables et le nombre de marqueurs de suppression à zéro) n'écrit aucun fichier et n'a donc aucun hachage ; elle se restaure sans cette option, et un fichier qui s'y trouve est refusé comme non listé. Un identifiant de sauvegarde sans manifeste ni fichiers est refusé comme introuvable, quelles que soient les options définies. Une sauvegarde dont le manifeste enregistre des lignes pour une table concernée qui n'a pas de fichier de données est refusée dans tous les modes de restauration, que la vérification soit activée ou non ; `--tables` permet de restaurer les autres tables, sauf si le manifeste enregistre aussi un hachage pour le fichier manquant, ce qui fait refuser toute la restauration tant que la vérification est activée. La fusion et la consolidation refusent elles aussi une telle entrée, ainsi qu'une entrée dont le fichier de données d'une table enregistrée avec des lignes n'en contient aucune. Une sauvegarde dont le manifeste enregistre des suppressions et qui ne contient aucun fichier de marqueurs de suppression est refusée dans les mêmes cas, car les lignes supprimées resteraient sinon en place ; `--tables` ne lève pas ce refus. `RestoreOptions.ApplyTombstones = false` restaure ses lignes sans les suppressions (`Authagonal.Restore` n'a pas d'option pour cela), sauf si le manifeste enregistre un hachage pour le fichier manquant et que la vérification est activée. La vérification peut être désactivée par programmation via `RestoreOptions.VerifyIntegrity` (par défaut `true`) ; les fichiers sont tout de même tous lus et analysés avant que quoi que ce soit ne change.

Avant que la première table ne soit touchée, chaque nom de table que la restauration écrirait, `--prefix` compris, est vérifié par rapport aux règles d'Azure (de 3 à 63 lettres et chiffres, ne commençant pas par un chiffre, et différent de `tables`), y compris lors d'une exécution à blanc.

Les tables sont ensuite appliquées une par une, dans l'ordre de l'ensemble des tables (`Users` en premier), les suppressions de chaque table après ses lignes. Si le service de stockage échoue en cours de route, l'erreur nomme les tables terminées, celle en cours et celles qui n'ont pas été commencées ; relancez la restauration une fois la cause corrigée. Une ligne isolée que le service rejette (une réponse 4xx) est comptée comme une erreur et la restauration continue. Une exécution à blanc ne peut pas prévoir un rejet, ses comptes peuvent donc différer de ceux de l'exécution réelle : elle compte la ligne comme restaurée et, si la ligne a été supprimée puis recréée, elle omet la suppression, que l'exécution réelle applique lorsque la nouvelle ligne est rejetée. Le répertoire temporaire (`TMPDIR`) doit avoir assez de place pour tous les fichiers concernés à la fois, à leur taille stockée. Les copies contiennent ce que contient l'archive (du texte chiffré pour une sauvegarde chiffrée), sont supprimées à la fin de la restauration et, sous Linux et macOS mais pas sous Windows, sont créées lisibles par leur seul propriétaire ; sous Linux et macOS, elles n'ont pas de nom sur le disque tant qu'elles sont ouvertes, de sorte qu'un processus tué n'en laisse aucune.

### Passer les clés par variable d'environnement, pas sur la ligne de commande {#pass-the-keys-by-environment-variable-not-on-the-command-line}

Les deux outils lisent `BACKUP_ENCRYPTION_KEY` et `BACKUP_MANIFEST_KEY`, et une sauvegarde planifiée doit les utiliser.

Une option devient la ligne de commande du processus. Dans Kubernetes, cela signifie que la spécification du CronJob contient littéralement la
clé de chiffrement de clés en base64 et la clé HMAC : toute personne disposant de `get`/`list` sur les cronjobs ou les pods de cet espace de noms peut lire les deux
avec `kubectl get cronjob -o yaml`, soit un ensemble de principaux bien plus large que les détenteurs du Secret, et un droit
couramment accordé aux tableaux de bord en lecture seule et aux comptes de service de CI. Les mêmes valeurs sont visibles dans
`/proc/<pid>/cmdline` pour tout processus du nœud, ainsi que dans l'historique du shell ou le journal de CI qui a assemblé la
commande. `--connection-string` dispose d'une voie par variable d'environnement exactement pour cette raison ; ce n'était pas le cas des deux clés qui protègent
l'archive.

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

Une option l'emporte toujours si les deux sont définies : une restauration ponctuelle interactive ne demande donc aucun changement.

Les hachages établissent que l'archive correspond au manifeste, et non que l'un ou l'autre est authentique : le manifeste se trouve sur la même cible que les données, si bien que quiconque peut réécrire `Clients.jsonl.gz` peut aussi réécrire la ligne qui enregistre son hachage. `--manifest-key` comble cette faille : la sauvegarde calcule un HMAC du manifeste, la restauration le vérifie, et la clé réside à un endroit que l'auteur de la sauvegarde ne peut pas atteindre. **La restauration échoue par défaut en mode fermé** : sans `--manifest-key`, elle refuse au lieu d'avertir, et `--allow-unauthenticated-manifest` est la dérogation explicite pour les archives écrites avant la signature des manifestes.

Un manifeste enregistre `TablePrefix`, `Source` et `RequestedTables`, et sa signature les couvre. Une version qui ne connaît pas ces propriétés ne peut pas authentifier un manifeste signé qui porte l'une d'elles : mettez à niveau ce qui restaure ou fusionne avec une clé de manifeste avant ce qui sauvegarde, ou en même temps. Les manifestes signés par des versions antérieures restent vérifiables.

### Sauvegardes incrémentales {#incremental-backups}

Passez `--incremental` pour ne sauvegarder que les entités modifiées depuis la dernière sauvegarde réussie. L'outil filtre sur la propriété intégrée `Timestamp` d'Azure Table Storage et suit le point haut dans un fichier `.lastbackup` du répertoire de sortie.

En l'absence de fichier `.lastbackup`, la première exécution incrémentale effectue une sauvegarde complète.

Chaque filtre incrémental sur `Timestamp` retranche une petite marge de sécurité (`BackupDefaults.WatermarkSkewMargin`, 5 minutes) avant de filtrer. Le point de reprise provient de l'horloge de l'appelant, alors que les horodatages des lignes sont apposés par le service de stockage : une modification validée à l'intérieur du décalage d'horloge échapperait sinon à cette exécution et à toutes les suivantes. Relire la marge coûte quelques lignes en double à chaque exécution, que la sémantique d'upsert de la restauration dédoublonne.

### Tables par défaut {#default-tables}

L'outil de sauvegarde inclut par défaut toutes les tables Authagonal (`BackupDefaults.Tables`) :

`Users`, `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `Clients`, `Grants`, `GrantsBySubject`, `GrantsByExpiry`, `SigningKeys`, `SsoDomains`, `SamlProviders`, `OidcProviders`, `UpstreamRefreshTokens`, `UserProvisions`, `OwedCompensations`, `MfaCredentials`, `MfaChallenges`, `MfaWebAuthnIndex`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`, `ScimGroupRoleMappings`, `Roles`, `UserRoles`, `Scopes`, `BrandingSets`, `AgentProfiles`, `ProvisioningApps`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships`, `OrganizationEvents`

`OwedCompensations` contient les suppressions de compensation qu'une transaction de [provisionnement](provisioning#compensating-deletes-and-owed-deletes) en échec doit encore à une application en aval.

`AgentProfiles`, `UserRoles` et `UpstreamRefreshTokens` font délibérément partie de l'ensemble : sans elles, un déploiement restauré serait discrètement plus faible que celui qui a été sauvegardé (les clients agents perdent leur plafond et leurs contrôles de consentement, les rôles sont définis mais personne ne les détient, les jetons de rafraîchissement amont disparaissent).

Les tables transitoires (`SamlReplayCache`, `OidcStateStore`, `RevokedTokens`) sont exclues par défaut, car leurs entrées sont bornées par la durée de vie des jetons ; incluez-les explicitement avec `--tables` si nécessaire. La table de journal des modifications `Tombstones` est gérée à part par le moteur de sauvegarde et ne doit pas être listée.

### Les clés de signature sont exclues par défaut {#signing-keys-are-excluded-by-default}

La table `SigningKeys` figure dans la liste de tables par défaut, mais elle est **filtrée des sauvegardes par défaut** (`BackupOptions.IncludeSigningKeys`, par défaut `false` ; la CLI ne l'active jamais). Pour les hôtes qui utilisent la source de clés locale (stockée en table), cette table contient la **clé privée** de signature des JWT, et l'écrire dans un fichier de sauvegarde en clair permettrait à quiconque lit la sauvegarde de forger des jetons. Cela vaut pour **tous** les hôtes : la signature des JWT n'est pas déléguée à Vault Transit, il n'existe donc aucune configuration dans laquelle la table `SigningKeys` ne contient pas de clé privée.

> ⚠️ N'activez `BackupOptions.IncludeSigningKeys` que si la cible de sauvegarde est elle-même chiffrée au repos et soumise à un contrôle d'accès. Il en va de même pour le reste de la sauvegarde : avec le fournisseur de secrets par défaut en **texte clair**, les sauvegardes contiennent aussi en clair les secrets des clients OIDC amont et les graines TOTP / MFA. Voir [Configuration → Fournisseur de secrets](configuration#secret-provider).

### `--tables` désigne des tables de l'ensemble sauvegardé
{: id="--tables-names-tables-from-the-backup-set"}

Seules les tables de l'ensemble déclaré (`BackupDefaults.Tables`, ou `KnownTables` ci-dessous) peuvent être désignées. Une table qui n'en fait pas partie est refusée d'emblée au lieu de
produire une archive que la restauration rejetterait. La liste autorisée de la restauration est ce même ensemble : une archive désignant
autre chose pourrait être écrite, hachée et signée, puis ne jamais être restaurée. Les tables transitoires (entrées de jetons
révoqués, compteurs de limitation de débit) sont délibérément exclues : elles expirent d'elles-mêmes, et restaurer des lignes périmées
ne sert à rien.

## Restauration {#restore}

**Désactivez les inscriptions pendant une restauration dans un déploiement en service.** L'index des e-mails et les profils utilisateur sont restaurés depuis des tables distinctes. Un nouvel utilisateur dont l'adresse est indexée vers un utilisateur sans profil reprend l'adresse : une adresse dont l'utilisateur n'a pas encore été restauré peut donc être inscrite. Bloquez `POST /api/auth/register` devant le serveur jusqu'à la fin de la restauration, et suspendez les autres voies qui créent des utilisateurs (provisionnement SCIM, première connexion par un fournisseur d'identité, l'API d'administration).

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### Options {#options-1}

| Option | Description |
|---|---|
| `--connection-string <conn>` | Chaîne de connexion Azure Table Storage (ou définissez la variable d'environnement `STORAGE_CONNECTION_STRING`) |
| `--input <dir>` | Répertoire de sauvegarde à partir duquel restaurer |
| `--mode <mode>` | Mode de restauration : `upsert` (par défaut), `merge` ou `clean` |
| `--tables <t1,t2,...>` | Liste des tables à restaurer, séparées par des virgules (par défaut : tous les fichiers `.jsonl`/`.jsonl.gz` de la sauvegarde) |
| `--prefix <prefix>` | Préfixe des noms de table (pour un stockage multi-locataire) |
| `--clean-env <env>` | Avec `--mode clean`, n'effacer que les lignes de cet environnement (préfixe de PartitionKey `<env>|`) |
| `--allow-clean-from-incremental` | Autoriser `--mode clean` à partir d'une sauvegarde incrémentale |
| `--allow-clean-all-envs` | Autoriser `--mode clean` sans `--clean-env`, ce qui vide toute la table |
| `--encryption-key <base64>` | La clé de chiffrement de clés de 32 octets avec laquelle la sauvegarde a été écrite. Obligatoire pour une archive chiffrée. Lit aussi `BACKUP_ENCRYPTION_KEY`. |
| `--manifest-key <base64>` | La clé HMAC avec laquelle la sauvegarde a été signée. **Obligatoire**, sauf avec `--allow-unauthenticated-manifest`. Lit aussi `BACKUP_MANIFEST_KEY`. |
| `--allow-unauthenticated-manifest` | Restaurer sans `--manifest-key`, en acceptant des hachages qui détectent la corruption mais pas la falsification |
| `--allow-unencrypted` | Avec `--encryption-key`, accepter une sauvegarde qui n'est pas chiffrée, ou le fichier `_tombstones` en clair d'une ancienne sauvegarde chiffrée restaurée sans `--manifest-key` (voir [Rejeu des marqueurs de suppression](#tombstone-replay)). N'accepte jamais un fichier de données en clair dans une sauvegarde chiffrée |
| `--allow-unverified` | Restaurer une sauvegarde dont le manifeste ne contient aucun hachage de fichier |
| `--dry-run` | Afficher ce qui serait restauré et nettoyé, sans rien écrire ni supprimer |

### Modes de restauration {#restore-modes}

| Mode | Comportement |
|---|---|
| `upsert` | Insère ou remplace chaque entité. Les données existantes sont écrasées. |
| `merge` | Insère ou fusionne. Les propriétés existantes absentes de la sauvegarde sont conservées, sauf sur une ligne que la sauvegarde enregistre comme supprimée puis recréée, qui est remplacée en entier : une colonne présente uniquement sur la cible est perdue. |
| `clean` | Supprime toutes les données existantes de chaque table que la sauvegarde a capturée, puis restaure. |

Les fichiers de sauvegarde compressés avec gzip (`.jsonl.gz`) sont détectés et décompressés automatiquement ; aucune option supplémentaire n'est nécessaire.

Une restauration fait aussi revenir en arrière les versions des [événements d'organisation](organizations#organization-events) avec le reste des données : chaque consommateur de ces événements doit donc abandonner ses repères de version appliquée et [relire l'état actuel](organizations#applying-events-in-a-consumer) avant d'en appliquer d'autres.

Une restauration `clean` nettoie chaque table que liste le manifeste, y compris une table qui était vide au moment de la sauvegarde et n'a donc pas de fichier de données, ainsi que chaque table pour laquelle la sauvegarde contient un fichier de données ; `--tables` limite lesquelles. `SigningKeys` n'est pas touchée, sauf si `RestoreOptions.IncludeSigningKeys` est activé. Une table que le manifeste ne liste pas et pour laquelle la sauvegarde ne contient aucun fichier de données n'est pas touchée : une table ajoutée par une version plus récente, une table exclue de la sauvegarde avec `--tables`, ou une table qui n'existait pas lorsque la sauvegarde a été prise. Il en va de même, avec un avertissement, d'une table listée hors de l'ensemble des tables de cette restauration (`KnownTables`) qui n'a pas de fichier de données ; une table qui en a un fait refuser toute la restauration, et `--tables` ne lève pas ce refus. La restauration d'une sauvegarde incrémentale avec `--allow-clean-from-incremental` ne nettoie que les tables pour lesquelles elle a des données. Les tables nettoyées sont affichées (`RestoreResult.CleanedTables`) ; avec `--dry-run`, elles sont affichées sous `Would clean` et rien n'est touché.

### Rejeu des marqueurs de suppression {#tombstone-replay}

La restauration applique le fichier `_tombstones` de la sauvegarde, les suppressions de chaque table après ses lignes : chaque clé enregistrée est supprimée des tables restaurées (`RestoreOptions.ApplyTombstones`, par défaut `true`). Les suppressions d'une sauvegarde incrémentale font tout autant partie de son état que ses upserts ; les ignorer ferait réapparaître des lignes supprimées, y compris celles effacées au titre du RGPD, lors de la restauration d'une séquence composée d'une sauvegarde complète et de sauvegardes incrémentales. Une clé supprimée puis recréée avant la sauvegarde figure à la fois dans les fichiers de données et dans le fichier de marqueurs de suppression ; la restauration la conserve, selon la même règle d'horodatage qu'applique une consolidation (voir [Consolidations](#rollups)). La règle compare l'horodatage de la ligne tel qu'il est enregistré dans les fichiers de données de cette sauvegarde ; elle a donc besoin que la table de la clé soit dans la sauvegarde. La plupart des stores journalisent une suppression juste avant de l'effectuer. Une ligne mise à jour entre les deux, et lue par la sauvegarde avant d'être supprimée, a un horodatage postérieur à la suppression ; elle compte donc comme recréée et est restaurée alors que la source ne la contient plus. La restauration de la sauvegarde incrémentale suivante la supprime normalement. Il peut ne pas en être ainsi lorsque le store journalise aussi ses écritures (voir [Sauvegardes incrémentales pilotées par le journal des modifications](#change-log-driven-incrementals)), car l'entrée de la mise à jour peut remplacer celle de la suppression dans le journal des modifications ; et une consolidation de la chaîne conserve la ligne jusqu'à la prochaine sauvegarde complète. La restauration garde les clés supprimées en mémoire pendant son exécution, environ 220 Mo par million de clés. Les sauvegardes complètes ne comportent pas de fichier de marqueurs de suppression. Lorsque vous restaurez une sauvegarde complète suivie de sauvegardes incrémentales, appliquez celles-ci de la plus ancienne à la plus récente, afin qu'une recréation ultérieure soit appliquée après une suppression antérieure. Le hachage du fichier de marqueurs de suppression est vérifié par rapport au manifeste, comme pour les fichiers de données, et, dans une sauvegarde chiffrée, il est chiffré comme eux.

Les versions antérieures écrivaient en clair le fichier de marqueurs de suppression d'une sauvegarde incrémentale chiffrée. Un tel fichier est accepté lorsqu'il correspond au hachage inscrit dans le manifeste et que le manifeste est authentifié (`ManifestKey` fournie et son MAC vérifié), et il est signalé par un avertissement (`RestoreOptions.OnWarning`, `MergeService.OnWarning`, `RollupService.OnWarning` ; la sortie d'erreur standard s'ils ne sont pas définis). Sans manifeste authentifié, le hachage ne prouve rien, puisque quiconque peut écrire sur la cible de sauvegarde peut réécrire les deux. La restauration refuse alors avant de modifier quoi que ce soit, sauf si `RestoreOptions.AllowUnencrypted` (`--allow-unencrypted`) est activé, auquel cas elle applique le fichier avec un avertissement. Cette option accepte aussi une sauvegarde qui n'est pas chiffrée du tout : ne l'activez que pour une sauvegarde que vous savez ancienne. Le `AllowUnencrypted` d'une fusion ou d'une consolidation ne vaut que pour une entrée qui n'est pas chiffrée du tout, pas pour ce fichier : fournissez la clé de manifeste, ou prenez une nouvelle sauvegarde complète. Un fichier de données d'une sauvegarde chiffrée n'est jamais accepté en clair.

### Aller-retour exact des types {#exact-type-round-trip}

Les lignes écrites avec le marqueur de format `"@v"` portent des annotations de type EDM explicites : la restauration reconstitue donc exactement les types de colonne d'origine (`Int64`, `Guid`, `Binary`, `DateTime`, `Double`) ; une chaîne sans annotation est restaurée en tant que chaîne. Les anciens fichiers de sauvegarde dépourvus du marqueur se rabattent sur une déduction fondée sur la forme des valeurs, conservée uniquement pour que les anciennes sauvegardes restent restaurables (cette déduction peut attribuer un mauvais type aux colonnes de chaînes ressemblant à un GUID ou à une date).

### Codes de sortie {#exit-codes}

| Code | Signification |
|---|---|
| `0` | Succès |
| `1` | Erreur (arguments manquants, entrée invalide) |
| `2` | Succès partiel (certaines entités ont rencontré des erreurs) |

### Un hôte avec ses propres tables : `KnownTables` {#a-host-with-its-own-tables-knowntables}

`BackupOptions.KnownTables` et `RestoreOptions.KnownTables` (tous deux `string[]?` ; null signifie `BackupDefaults.Tables`) déclarent l'ensemble des tables qu'une archive de votre déploiement peut légitimement désigner. Un hôte qui stocke ses propres données à côté de celles d'Authagonal et sauvegarde les deux dans une même archive doit le définir ; sinon, chaque sauvegarde désignant ces tables est refusée d'emblée (`BackupService.cs:48`) et chaque restauration refuse l'archive (`RestoreService.cs:17,167`).

- L'hôte déclare l'ensemble à l'avance. Il n'est jamais déduit de l'archive, et c'est tout l'intérêt : ce n'est pas à une archive de choisir quelles tables une restauration écrit.
- Passez le **même** ensemble aux deux options. Une sauvegarde effectuée avec un ensemble plus large ne se restaure qu'au moyen d'une restauration qui déclare le même ensemble.

### Restaurer une sauvegarde complète et ses sauvegardes incrémentales {#restoring-a-full-backup-and-its-incrementals}

Une exécution de restauration prend une seule sauvegarde. L'ordre des exécutions séparées relève de votre responsabilité : d'abord la sauvegarde complète, puis chaque sauvegarde incrémentale qui la suit, de la plus ancienne à la plus récente. Une restauration ne peut pas savoir qu'une exécution a été omise, répétée ou faite dans le désordre, et rien ne permet de savoir que la dernière sauvegarde incrémentale manque. Pour qu'une chaîne soit vérifiée, fusionnez-la d'abord et restaurez la sauvegarde fusionnée (voir [Ce qu'une fusion vérifie](#what-a-merge-checks)). Une restauration avertit toutefois (`RestoreOptions.OnWarning` ; la sortie d'erreur standard s'il n'est pas défini) lorsque le manifeste désigne un autre identifiant que celui sous lequel il a été lu, comme pour un répertoire de sauvegarde copié ou renommé, et ne la refuse pas pour autant. L'outil de restauration tire l'identifiant de la dernière partie de `--input` : un lien tel que `latest`, ou un volume monté sous un autre nom, produit donc cet avertissement pour une sauvegarde parfaitement saine.

## Utiliser la bibliothèque {#using-the-library}

Le paquet NuGet `Authagonal.Backup` expose les mêmes opérations par programmation, pour des services d'arrière-plan ou une orchestration personnalisée :

| Type | Rôle |
|---|---|
| `BackupService` | Exécute une sauvegarde complète ou incrémentale sur un `TableServiceClient`, en écrivant vers un `IBackupTarget` |
| `RestoreService` | Vérifie les hachages et réécrit une sauvegarde dans Table Storage |
| `MergeService` | Combine en flux une sauvegarde complète et ses sauvegardes incrémentales (avec leurs marqueurs de suppression) en une vue de l'état courant |
| `RollupService` | Consolide des sauvegardes incrémentales en une nouvelle sauvegarde complète, en supprimant éventuellement les sauvegardes d'origine |
| `BackupOptions` / `RestoreOptions` | Configuration propre à chaque exécution |
| `BackupDefaults` | Liste de tables par défaut et préréglages du journal des modifications |
| `IBackupSource` / `IBackupTarget` | Abstractions de stockage ; `FileSystemBackupSource` / `FileSystemBackupTarget` sont les implémentations intégrées. Implémentez `IBackupTarget` pour écrire vers un stockage blob ou ailleurs. |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### Sauvegardes incrémentales pilotées par le journal des modifications {#change-log-driven-incrementals}

Azure Table Storage n'indexe que `PartitionKey` et `RowKey` : une sauvegarde incrémentale filtrée sur `Timestamp` reste donc un balayage complet de chaque table. Pour l'éviter, les stores d'Authagonal enregistrent chaque modification dans un journal des modifications via le point d'extension `IChangeWriter` (`Authagonal.Core`), implémenté pour Azure par `TableChangeWriter` (`Authagonal.AzureProvider`). Il s'agit d'une seule table physique, toujours nommée `Tombstones` : PK = le nom logique de la table, RK = `"{pk}|{rk}"`, une colonne `Op` valant `"U"` (upsert) ou `"D"` (suppression), et des colonnes `OrigPK`/`OrigRK` qui font foi (un `|` à l'intérieur de la PartitionKey d'origine rend ambigu le découpage de la RowKey composite : le lecteur de sauvegarde se fie donc aux colonnes et ne recourt au découpage que pour les anciennes lignes). Chaque clé correspond à une seule ligne (upsert avec remplacement), si bien que la dernière opération d'une fenêtre de sauvegarde l'emporte.

Lorsque la voie du journal des modifications est activée, une sauvegarde incrémentale énumère les entrées `Op = "U"` du journal des modifications d'une table depuis le point de reprise et lit ponctuellement chaque ligne en vigueur au lieu de balayer la table. La fonctionnalité est **optionnelle et désactivée par défaut** : `BackupOptions.ChangeLoggedTables` null ou vide signifie que toutes les tables restent sur la voie du balayage ; le mécanisme est donc livré inerte jusqu'à une activation délibérée (un déploiement ne peut pas manquer sans avertissement des lignes modifiées par du code antérieur à la capture). Deux préréglages :

| Préréglage | Contenu |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | Les tables dont les écritures sont intégralement capturées par le journal des modifications : `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `ScimGroupRoleMappings`, `ProvisioningApps`, `OwedCompensations`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | Le même ensemble plus `Users`. Les écritures d'état de connexion de Users ne sont délibérément pas capturées (chemin critique, faible valeur) : ce préréglage n'est donc **sûr que si vous exécutez aussi le balayage complet de secours décrit ci-dessous** |

La propriété `ChangeLogTables` du manifeste liste les tables qu'une exécution a lues via le journal des modifications ; null ou vide signifie que l'exécution a eu une couverture complète par balayage (une sauvegarde complète, une sauvegarde incrémentale par simple balayage ou un balayage de secours).

### Balayage complet de secours {#full-scan-backstop}

Comme la capture par le journal des modifications peut manquer des écritures (champs d'état de connexion, auteurs d'écritures qui ne passent pas par les stores, pods exécutant du code antérieur à la capture pendant un déploiement), associez les sauvegardes incrémentales par journal des modifications à un nouveau balayage complet périodique. Définissez `BackupOptions.WatermarkOverride` sur l'horodatage du dernier balayage à couverture complète et laissez `ChangeLoggedTables` non défini pour cette exécution : la sauvegarde incrémentale filtre alors sur `Timestamp` sur toute la fenêtre écoulée depuis ce balayage, et récupère tout ce que le journal des modifications n'a jamais capturé. Un balayage de secours quotidien, en complément de sauvegardes incrémentales horaires par journal des modifications, constitue une cadence raisonnable. Les suppressions sont la seule catégorie de modification qui ne se rattrape pas d'elle-même (un balayage des lignes en vigueur ne peut pas voir une ligne qui a disparu) : c'est pourquoi les stores écrivent le marqueur de suppression **avant** de supprimer la ligne de données.

**Un balayage de secours ne remplace pas les sauvegardes incrémentales qui le précèdent.** Une fois le journal des modifications purgé, n'en retirez aucune de la chaîne, ni pour les suppressions ni pour l'état de connexion. Un balayage de secours lit les lignes présentes au moment où il s'exécute : des suppressions antérieures, il ne contient donc que celles dont les entrées figurent encore dans le journal des modifications, et de l'état de connexion antérieur, seulement ce qui a été écrit depuis son `Watermark`. Lorsque le balayage remonte assez loin, une fusion l'accepte sans la sauvegarde incrémentale qui le précède, et une ligne supprimée avant la purge réapparaît.

Tous les filtres incrémentaux, balayage de secours compris, retranchent `BackupDefaults.WatermarkSkewMargin` (5 minutes) du point de reprise ; les appelants qui purgent le journal des modifications après une sauvegarde doivent borner la purge avec la même marge, faute de quoi ils suppriment des lignes dont la prochaine exécution a encore besoin.

### Consolidations {#rollups}

`RollupService.RollupAsync` fusionne une sauvegarde complète et ses sauvegardes incrémentales en une nouvelle sauvegarde complète ; `RollupAndCleanAsync` supprime en plus les sauvegardes d'origine ensuite. Le paramètre optionnel `newBackupId` nomme le résultat (null produit un identifiant fondé sur l'horodatage) ; un instantané conservé à part (par exemple une consolidation hebdomadaire) doit passer son identifiant ici, car la rétention fondée sur les identifiants liste les identifiants physiques des sauvegardes, et non les manifestes.

Une consolidation à laquelle on donne un identifiant de sauvegarde sans manifeste ni fichiers, complète ou incrémentale, est refusée comme introuvable avant que quoi que ce soit ne soit écrit ou supprimé. Celle à laquelle on donne une sauvegarde incrémentale comme sauvegarde complète est refusée de la même façon.

Une consolidation refuse, comme le fait la restauration, un fichier que son manifeste ne liste pas, avant d'écrire quoi que ce soit. Cela vaut pour un fichier de données lorsque le manifeste enregistre des hachages de fichiers, enregistre une sauvegarde qui n'a rien capturé ou a été vérifié avec une `manifestKey`, et pour un fichier `_tombstones` seulement avec une `manifestKey` : les sauvegardes incrémentales plus anciennes n'enregistraient aucun hachage pour lui. Un fichier de données est ce que la restauration considère comme tel, c'est-à-dire tout fichier ne commençant pas par `_` qui a un nom avant son extension ; un `README.md` ou un `Users.jsonl.bak` égaré est donc refusé. Une sauvegarde sans hachages ni `manifestKey` peut contenir des fichiers de données non listés, mais chacun doit être nommé `{table}.jsonl` ou `{table}.jsonl.gz` pour une table de l'ensemble de la sauvegarde ou d'un manifeste source. Lorsque les deux existent pour une même table, une consolidation ne lit que le `.jsonl.gz`.

Lors d'une fusion, et lors de la restauration d'une sauvegarde incrémentale, les marqueurs de suppression s'appliquent selon l'ordre des horodatages : une suppression n'efface une ligne capturée que si le `Timestamp` de la ligne n'est pas postérieur au `DeletedAt` du marqueur (à horodatages égaux, la suppression l'emporte). Une clé supprimée tôt dans la fenêtre puis recréée plus tard a à la fois un marqueur de suppression et une capture en vigueur, et la ligne recréée survit à la consolidation. Les anciens marqueurs de suppression dépourvus de `DeletedAt` suppriment sans condition.

### Ce qu'une fusion vérifie {#what-a-merge-checks}

`MergeService` et `RollupService` prennent une sauvegarde complète puis ses sauvegardes incrémentales. Avant toute écriture, ils vérifient les manifestes :

- chaque entrée a un manifeste qui désigne l'identifiant sous lequel il a été lu, et aucun identifiant n'est listé deux fois ;
- la première entrée est une sauvegarde complète et chacune des suivantes une sauvegarde incrémentale ;
- toutes les entrées ont été prises avec le même préfixe de table, lorsque les manifestes l'enregistrent. Les archives écrites par des versions antérieures ne le font pas : pour celles-là, une fusion émet un avertissement quand les sauvegardes incrémentales désignent des sauvegardes complètes différentes dans `ParentBackupId` ;
- chaque entrée a été lue dans le même compte de stockage, à la même adresse, lorsque les manifestes l'enregistrent (`Source`, une empreinte du point de terminaison du compte et du préfixe de table ; une sauvegarde fusionnée porte celle de sa complète). Le schéma, un port par défaut, la casse et un jeton SAS ne changent rien. Un compte qui a été déplacé, ou que l'on atteint désormais à une autre adresse, demande une nouvelle sauvegarde complète ;
- chaque sauvegarde incrémentale couvre toutes les tables que liste la sauvegarde complète, ainsi que toutes celles dont une sauvegarde incrémentale qui la précède contient des lignes. Une sauvegarde prise avec un `Tables` plus restreint ne dit rien des modifications des autres tables. Une table supprimée du stockage depuis lors manque de la même façon, puisqu'une exécution laisse de côté une table qui n'existe pas : prenez une nouvelle sauvegarde complète. Une table suivie par le journal des modifications (voir [Sauvegardes incrémentales pilotées par le journal des modifications](#change-log-driven-incrementals)) fait exception : une sauvegarde incrémentale liste encore une table supprimée, sans lignes, et n'est pas refusée. Une table supprimée puis recréée entre deux sauvegardes ne l'est pas non plus. Dans les deux cas, les anciennes lignes restent dans la fusion : prenez une nouvelle sauvegarde complète ;
- aucune sauvegarde incrémentale n'a eu à lire une table que la sauvegarde complète n'avait pas à lire, et aucune n'a été dispensée d'en lire une que celle-ci devait lire. Une exécution consigne dans `RequestedTables` la liste qu'elle a reçue, que chaque table existe ou non, avec `SigningKeys` seulement lorsque `IncludeSigningKeys` est activé. La sauvegarde complète ne contient rien d'une table qui ne lui a pas été demandée : les lignes présentes avant le début des modifications de la sauvegarde incrémentale seraient donc perdues. Une sauvegarde incrémentale à laquelle moins de tables ont été demandées est refusée elle aussi, car elle peut tenir lieu d'une sauvegarde manquante de cette chaîne. Elle n'appartient pas pour autant à une autre chaîne : `IncludeSigningKeys` ne fait pas partie de la portée du `Watermark`, et après sa désactivation la sauvegarde incrémentale suivante poursuit donc le même `Watermark`. Prenez une nouvelle sauvegarde complète, et ne retirez une telle sauvegarde de la liste que si elle appartient à une chaîne dotée de sa propre sauvegarde complète. Sinon, la sauvegarde incrémentale suivante part de son `Watermark` : si celle-ci est listée, la fusion la refuse à cause du trou, et s'il n'y en a pas, rien dans les manifestes ne montre qu'il manque des modifications. Des planifications qui ne diffèrent que par `IncludeSigningKeys` partagent un `Watermark` : gardez-les dans des répertoires distincts. Une table demandée aux deux et créée après la sauvegarde complète est acceptée ;
- aucune entrée ne liste une table qu'une entrée précédente a dans une autre casse (`users` après `Users`) : une fusion les traiterait comme deux tables, et une suppression enregistrée sous l'une pourrait ne pas atteindre les lignes conservées sous l'autre. Prenez une nouvelle sauvegarde complète, et gardez la même écriture dans `--tables` à chaque exécution ;
- les sauvegardes incrémentales sont listées de la plus ancienne à la plus récente, d'après `BackupTimestamp` ;
- chaque sauvegarde incrémentale consigne un `Watermark`, c'est-à-dire jusqu'où remontent ses modifications, et rien ne manque entre elles : il n'est pas postérieur au `BackupTimestamp` de la précédente (antérieur est normal, comme pour un balayage de secours) ;
- la première sauvegarde incrémentale n'a pas été prise avant les données que contient la sauvegarde complète, et ne laisse aucun trou après elles.

Un `ParentBackupId` différent n'est pas refusé, car une consolidation ne change pas ce que désignent les sauvegardes incrémentales ultérieures, et une sauvegarde incrémentale qui démarre pendant l'exécution d'une sauvegarde complète désigne la complète qui précède celle-ci. Une sauvegarde faite par une version antérieure n'enregistre pas de `Source` et n'est pas comparée ; une chaîne de telles sauvegardes n'est donc pas distinguée d'une chaîne de même préfixe issue d'un autre compte de stockage : conservez-les dans des stockages séparés, avec des clés de manifeste séparées. L'absence de la dernière sauvegarde incrémentale ne peut pas être détectée.

Les contrôles d'ordre et de trous comparent la période que couvre chaque sauvegarde, et non ce qu'elle a lu. Lorsque deux exécutions se chevauchent, ou qu'une exécution échoue après avoir écrit son manifeste, deux sauvegardes peuvent couvrir la même période, et la perte de l'une d'elles peut passer inaperçue. Si la sauvegarde perdue était le seul balayage complet de `Users` pour cette période et que l'autre a lu `Users` dans le journal des modifications, l'état de connexion écrit alors, qu'une exécution fondée sur le journal ne contient pas (voir [Balayage complet de secours](#full-scan-backstop)), manque sans avertissement. Ne laissez pas les exécutions d'une même chaîne se chevaucher, et donnez à chaque planification son propre répertoire ou préfixe de table.

Lorsque la sauvegarde complète consigne `RequestedTables`, une sauvegarde incrémentale prise après un changement de l'ensemble des tables ne peut pas être fusionnée sur elle : après une mise à niveau qui ajoute une table à l'ensemble par défaut, après l'ajout ou le retrait d'une table dans `Tables`, ou après l'activation ou la désactivation de `IncludeSigningKeys`. Prenez une nouvelle sauvegarde complète. Avec la cible système de fichiers, une liste `Tables` qui n'y a jamais été exécutée lance normalement d'elle-même une nouvelle sauvegarde complète, car le `Watermark` est conservé par préfixe de table et par liste. Ce n'est pas le cas lorsque le répertoire contient un `.lastbackup` sans portée, écrit par des exécutions sans préfixe de table ni liste : une exécution sans `Watermark` propre s'y rabat, que l'hôte ait ou non un préfixe de table, et prend une sauvegarde incrémentale. Une sauvegarde incrémentale ayant moins de tables que sa complète provient plutôt de la désactivation de `IncludeSigningKeys`, d'une liste `Tables` donnée à un hôte qui exécutait l'ensemble par défaut lorsque ce repli s'applique, d'une table retirée de l'ensemble par défaut, d'une cible qui ignore la portée du `Watermark`, ou de `WatermarkOverride`. Une sauvegarde complète prise par une version antérieure ne consigne aucune liste : sur elle, une sauvegarde incrémentale ayant plus de tables est fusionnée avec un avertissement, et une à laquelle manque une table que la complète liste reste refusée. `BackupService` avertit via `OnWarning` lorsqu'une sauvegarde incrémentale lit une table qui n'avait pas été demandée à la sauvegarde complète qu'elle suit, ou n'en lit pas une qui lui avait été demandée (ou, si celle-ci ne consigne aucune liste, une qu'elle contient), afin qu'une nouvelle sauvegarde complète puisse être prise avant qu'une fusion ne refuse les deux. Il le fait à condition de pouvoir lire le manifeste de celle-ci : via `ChainSource`, ou via la cible si elle est aussi une source. L'outil de sauvegarde le fait. Lorsqu'une consolidation a supprimé cette sauvegarde complète, il n'avertit que si aucune sauvegarde complète présente ne convient, en comptant celles de même préfixe de table et de même compte de stockage, et celles qui ne consignent ni l'un ni l'autre, telles que les versions antérieures les écrivaient. L'avertissement ne nomme une sauvegarde complète que si elle consigne le préfixe de table et le compte de stockage de l'exécution elle-même. Un répertoire peut contenir les sauvegardes d'autres hôtes ; pour toute autre complète, il ne donne donc pas de nom et dit pourquoi. Une complète avec liste convient si les mêmes tables lui ont été demandées. Une sans liste convient si elle ne contient rien que la sauvegarde incrémentale ne lise et si ses données ne s'arrêtent pas avant le moment où la sauvegarde parente a été prise. Une telle sauvegarde peut appartenir à une autre chaîne et dater d'une version antérieure ; rien n'est alors signalé, bien qu'une fusion refuse la sauvegarde incrémentale avec sa propre complète.

Une sauvegarde fusionnée ou consolidée consigne les `RequestedTables` de sa sauvegarde complète, et non ce qui a été demandé à ses sauvegardes incrémentales. Une sauvegarde faite par une version antérieure n'en consigne aucun, et une chaîne dont une entrée en est dépourvue est fusionnée avec un avertissement. Lorsque la sauvegarde complète le consigne, chaque sauvegarde incrémentale reste vérifiée quant aux tables en plus, d'après sa propre liste ou à défaut d'après les tables qu'elle liste, et quant aux tables en moins seulement si elle consigne une liste. Lorsqu'elle ne le consigne pas, rien n'est refusé à ce titre, car une table qu'elle ne liste pas n'existait peut-être tout simplement pas. Ce dont une fusion ou une consolidation a averti n'est pas consigné dans son résultat : une consolidation qui a averti lors de sa création ne dit rien lorsqu'elle est ensuite fusionnée ou restaurée seule ; lisez donc ses avertissements à ce moment-là.

Le `Watermark` n'est certain que pour les tables que liste la sauvegarde complète. Pour une table apparue pour la première fois après la sauvegarde complète, une sauvegarde incrémentale à laquelle elle n'a pas été demandée pourrait tenir lieu d'une sauvegarde manquante à laquelle elle l'avait été ; la comparaison des tables demandées ne l'empêche que lorsque la sauvegarde complète et la sauvegarde incrémentale consignent toutes deux une liste.

Deux sortes d'entrées sont refusées et peuvent être retirées de la liste. Une sauvegarde sans manifeste ne s'est pas terminée : le manifeste est écrit en dernier, et le point de reprise n'avance qu'après lui, si bien que la sauvegarde incrémentale suivante couvre la même fenêtre. Un hôte qui construit sa liste à partir des identifiants présents dans le stockage doit les ignorer, sans quoi toutes les consolidations ultérieures sont refusées. Et une sauvegarde incrémentale qui a démarré juste avant la sauvegarde complète derrière laquelle elle est listée : la complète et l'incrémentale suivante contiennent tout ce qu'elle contient. Les identifiants sont précis à la seconde et placent la complète en premier ; cela se produit donc lorsque les deux sont planifiées au même instant. Cela ne vaut pas pour une consolidation : une sauvegarde incrémentale refusée parce qu'elle est antérieure aux données de celle-ci peut contenir des changements qui manquent à la consolidation.

Une sauvegarde complète prise entre deux sauvegardes incrémentales déplace le point de reprise, si bien qu'une chaîne ne peut pas la dépasser : ce qui a changé entre la dernière sauvegarde incrémentale antérieure à cette complète et la complète elle-même ne se trouve dans aucune incrémentale. Commencez la fusion suivante à partir de la sauvegarde complète la plus récente.

Une sauvegarde fusionnée ou consolidée enregistre dans `Watermark` l'endroit où s'arrêtent ses données. Les consolidations produites par des versions antérieures ne le faisaient pas : on considère qu'une telle consolidation contient des données jusqu'au moment où elle a été écrite, de sorte qu'une sauvegarde incrémentale prise avant est refusée, et qu'une sauvegarde manquante entre la dernière entrée de la consolidation et ce moment n'est pas détectée.

Pour une chaîne que vous avez vérifiée à la main, `AllowUncheckedChain` (sur les deux services, désactivé par défaut) ne conserve que la première de ces vérifications et le refus d'une sauvegarde incrémentale passée comme sauvegarde complète, et signale chaque utilisation via `OnWarning`. Cela lève les vérifications portant sur les modes des entrées, le préfixe de table, `Source`, les tables couvertes et demandées, la casse des noms de table, l'ordre et les trous. Cela ne lève pas le refus d'une entrée non chiffrée.

Les vérifications ne valent que ce que valent les manifestes. Passez la clé de manifeste (`manifestKey` ; `MergeToCallbackAsync` a une surcharge qui l'accepte) pour que chacun soit d'abord authentifié ; sans elle, un manifeste est pris tel qu'il est trouvé.

Avec une `encryptionKey`, chaque entrée doit être chiffrée. Une entrée dont le manifeste n'enregistre aucune clé de contenu est refusée avant que quoi que ce soit ne soit écrit ou supprimé, comme le fait une restauration. Pour les archives antérieures au chiffrement des sauvegardes, activez `AllowUnencrypted` (sur les deux services, désactivé par défaut) : chaque entrée de ce type est signalée via `OnWarning`, et ce qui est écrit est chiffré. Une consolidation dont les entrées remontent à avant l'activation du chiffrement en a besoin.

Une fusion ou une consolidation n'écrit pas par-dessus l'une de ses entrées : un identifiant de sortie égal à celui d'une entrée, sans tenir compte de la casse, est refusé avant toute écriture, qu'il ait été passé comme `newBackupId` ou déduit de l'heure (`RollupService` attend la seconde suivante plutôt que de déduire l'identifiant d'une entrée). Une sauvegarde déjà présente sous l'identifiant de sortie et qui n'est pas une entrée est toujours écrasée : les fichiers de même nom sont remplacés, et tout autre fichier reste en place, sans figurer dans le nouveau manifeste.

`RollupAndCleanAsync` ne supprime les entrées qu'après avoir relu la nouvelle sauvegarde et l'avoir comparée à son manifeste : les hachages des fichiers, l'absence de fichier de données ou de marqueurs de suppression non listé, et le MAC lorsqu'une clé de manifeste est fournie. La lecture passe par la source ; si la cible est un autre stockage, définissez `RollupService.VerifySource` sur une source qui le lit.

## Docker {#docker}

L'outil de sauvegarde est livré avec un Dockerfile (`tools/Authagonal.Backup/Dockerfile`) pour l'exécuter en CI ou sans installer le SDK .NET :

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

L'outil de restauration n'a pas d'image ; exécutez-le avec le SDK .NET (`dotnet run --project tools/Authagonal.Restore`).

## Planifier les sauvegardes {#scheduling-backups}

En production, exécutez l'outil de sauvegarde selon une planification (par exemple une sauvegarde complète quotidienne et une sauvegarde incrémentale horaire) :

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

Les hôtes qui intègrent la bibliothèque exécutent généralement des sauvegardes incrémentales horaires avec la voie du journal des modifications activée, un balayage complet de secours quotidien et des consolidations périodiques pour borner la chaîne des sauvegardes incrémentales.

Pour la conception qui sous-tend ces sauvegardes, voir [Sauvegarder Azure Table Storage : une approche pratique](whitepaper-table-storage-backup).

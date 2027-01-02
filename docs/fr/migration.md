---
layout: default
title: Migration
locale: fr
---

# Migration depuis Duende IdentityServer

Le paquet `Authagonal.Migration` effectue une migration ponctuelle de Duende IdentityServer + SQL
Server vers les stockages d'Authagonal. Le même moteur est disponible de deux façons :

- **Exécuteur hébergé** (recommandé) : un service d'arrière-plan au sein de votre hôte Authagonal, qui
  exécute la migration une seule fois au déploiement, sous réserve de détenir le rôle de leader du cluster, sans bloquer le démarrage.
- **CLI** : `tools/Authagonal.Migration.Cli`, pour des exécutions locales ou hors ligne vers une cible Table Storage.

SqlClient ne se trouve que dans ce paquet ; les hôtes qui ne migrent pas n'en héritent donc jamais.

## Avant la mise à niveau : terminez une migration inachevée {#before-you-upgrade-finish-an-unfinished-migration}

**Si une exécution de migration d'une version ou d'un build antérieur s'est arrêtée, ou a échoué avant la fin de sa passe MFA, terminez la migration avec la [CLI](#cli) de cette version avant que le serveur mis à niveau n'accepte des connexions.**

- **Pourquoi.** Les utilisateurs écrits par cette exécution peuvent avoir la MFA activée et encore aucun facteur. Tant qu'aucune passe MFA n'a réussi, le serveur mis à niveau propose à un tel utilisateur une nouvelle configuration après son mot de passe. Une fois celle-ci terminée, l'authentificateur de la source n'est jamais importé.
- **L'exécuteur hébergé ne peut pas le faire.** Il s'exécute en arrière-plan d'un serveur déjà à l'écoute (par défaut il démarre 30 secondes plus tard). Laissez-le désactivé pendant que la CLI s'exécute.
- **Êtes-vous concerné ?** Oui si le rapport de votre dernière exécution réelle contient une erreur `Mfa:`, ou si cette exécution n'a jamais fini. Pour le vérifier, lancez la CLI de cette version avec `--DryRun true` : un `MfaCredentialsCreated` supérieur à `0` signifie qu'il reste des facteurs à copier (ceux des utilisateurs qui ne sont pas encore dans la cible comptent aussi). Elle nomme aussi, dans un avertissement, toute personne qui a déjà un facteur à elle à la place de celui de la source.

Exécutez la CLI jusqu'à ce qu'elle se termine avec `0`. Si la CLI ne peut pas écrire dans votre cible, parce qu'elle chiffre les données personnelles ou n'est pas Azure Table Storage, tenez les connexions à l'écart du serveur mis à niveau jusqu'à ce que l'exécuteur hébergé ait terminé sans erreur. Donnez à l'exécuteur une nouvelle `Migration:Version` : une version antérieure à la v0.22.0 pouvait marquer une exécution comme terminée alors qu'une passe avait échoué, et l'exécuteur ignore une version terminée. Quelle que soit votre cible, il conserve ce marqueur dans Azure Table Storage ; il a donc besoin de `Storage:ConnectionString` ou de `Storage:TableServiceUri`. Sur un hôte SQL ou DynamoDB qui enregistre son fournisseur avant `AddAuthagonal`, comme le montre [Installation](installation), l'un ou l'autre de ces paramètres dans la configuration du serveur déplace aussi son trousseau de clés Data Protection vers Azure Blob Storage : les personnes déjà connectées sont alors déconnectées. Si votre serveur ne fonctionne pas avec l'un d'eux aujourd'hui, ne le donnez qu'à `AddAuthagonalDuendeMigration`, dans un `IConfiguration` à part qui contient aussi la section `Migration`, et le trousseau de clés reste où il est.

## Exécuteur hébergé {#hosted-runner}

Ajoutez-le après `AddAuthagonal` (il dépend des stockages, du fournisseur de secrets et du rôle de leader du cluster) :

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

Le second appel `Map` est obligatoire et distinct : ce paquet référence `Authagonal.Server`, si bien que
`MapAuthagonalEndpoints` ne peut pas l'atteindre. Sans lui, `GET /admin/migration/status` répond 404,
ce qui est indiscernable d'un refus de la politique `IdentityAdmin`, et l'exécution journalise un avertissement au démarrage
pour le signaler.

Configurez-le via la section `Migration` :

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

L'exécuteur :

1. Attend `StartupDelaySeconds` (les services d'initialisation terminent d'abord ; le démarrage n'est jamais bloqué).
2. Ne fait rien si un marqueur `Completed` non `DryRun` existe déjà pour `Version`.
3. Attend jusqu'à `LeaseWaitMinutes` de devenir leader du cluster (un seul pod exécute la migration).
4. Écrit un marqueur `Started`, exécute le moteur, puis un marqueur `Completed`/`Failed` accompagné du rapport.

La perte du rôle de leader en cours d'exécution annule le moteur ; le nouveau leader relance l'exécution, sans risque puisque chaque passe est
idempotente. Suivez la progression sur `GET /admin/migration/status` (protégé par la politique `IdentityAdmin`).

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(Pas de séparateur `--` après le nom de l'image.) Ou depuis les sources :

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

La ligne de commande est vérifiée avant toute connexion et toute écriture. Un argument que l'outil ne connaît pas, une option sans sa valeur ou une valeur qu'il ne sait pas lire (un commutateur auquel on donne autre chose que `true` ou `false`, un mode qu'il n'a pas) est signalé et l'outil se termine avec le code `1`. Un commutateur seul signifie `true`, `--dry-run` est identique à `--DryRun`, et les noms comme les valeurs ne tiennent pas compte de la casse. `--help` liste les options. Une exécution à blanc n'écrit rien dans la cible et n'y crée aucune table.

## Ce qui est migré {#what-gets-migrated}

| Source (SQL Server) | Cible | Remarques |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Utilisateurs + index d'e-mail et de nom | Identifiants conservés tels quels. Regroupement des revendications : `given_name`→FirstName, `family_name`→LastName, `company`→CompanyName, `org_id`→OrganizationId (variantes xmlsoap comprises) ; les revendications d'e-mail sont abandonnées ; tout le reste → attributs personnalisés. Les types de revendication se comparent sans tenir compte de la casse : `Company`, `company` et `COMPANY` forment donc une seule revendication, et tout autre type de revendication, `Industry` par exemple, arrive, quelle que soit sa casse, comme un seul attribut personnalisé ; les revendications sont lues dans l'ordre de leur `Id` et la dernière ligne d'un type l'emporte. Les hachages de mot de passe nuls (utilisateurs uniquement en SSO externe) ne posent pas de problème. Lorsque la table source `AspNetUsers` les contient, les colonnes `FirstName`, `LastName`, `DateCreated`, `IsBlocked`, `IsDeleted`, `ChangePassword` et `PhoneNumberConfirmed` sont également reprises (schémas de type IdentityExpress ; un schéma Duende simple sans ces colonnes se migre comme avant) : une colonne `FirstName`/`LastName` non vide l'emporte sur les revendications `given_name`/`family_name`, un utilisateur bloqué ou supprimé est migré inactif (`IsActive = false`, il ne peut donc pas se connecter), `DateCreated` devient la date de création de l'utilisateur (à défaut, la date de la migration), `ChangePassword` oblige l'utilisateur à changer son mot de passe à sa première connexion par mot de passe, et `PhoneNumberConfirmed` est conservé à côté du numéro de téléphone (voir plus bas). Les hachages BCrypt, ASP.NET Identity V2 et ASP.NET Identity V3 (toutes les PRF de Microsoft : HMAC-SHA1, SHA256, SHA512) sont vérifiés sans modification et convertis en PBKDF2 natif à la connexion suivante. |
| `AspNetUserLogins` | UserLogins | Une connexion externe que la cible a sur un autre utilisateur y reste, avec un avertissement ; parmi plusieurs lignes source pour un même fournisseur et une même clé, l'emporte celle d'un utilisateur non supprimé, puis non bloqué, puis d'identifiant le plus petit |
| `AspNetRoles` + `AspNetUserRoles` | Rôles + liens utilisateur-rôle | Une table de correspondance identifiant de rôle→nom résout les attributions des utilisateurs |
| `ApiScopes` + `IdentityResources` | Scopes | Les noms existants (issus de l'initialisation) sont ignorés ; les revendications des scopes sont copiées |
| `Clients` Duende + tables enfants | Clients | Secrets étiquetés `SHA256$`/`SHA512$` selon la longueur du condensé (les autres sont abandonnés avec un avertissement) ; secrets expirés ignorés ; les clients issus de la configuration l'emportent (ignorés) |
| `ApiResources` Duende | (aplaties) | Audiences → clients créés par la migration ; revendications des ressources → scopes créés par la migration |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | Le CSV `AllowedDomains` est découpé en enregistrements de domaines SSO |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | Même découpage des domaines |
| `AspNetUserTokens` (`AuthenticatorKey`, `RecoveryCodes`) | MfaCredentials | Secret TOTP base32→protégé (`duende-totp`) ; codes de récupération hachés (`duende-rc-{n}`) ; uniquement pour un utilisateur avec `TwoFactorEnabled` ; écrits avant la ligne d'un utilisateur que l'exécution crée ; un utilisateur déjà dans la cible avec un identifiant confirmé, quel qu'il soit, est ignoré |
| `PersistedGrants` Duende (jetons d'actualisation) | Octrois | **Impossible avec un Duende standard**, voir ci-dessous. Exige `MigrateRefreshTokens` *et* `SourceGrantKeysAreUnhashed` ; sinon, ignoré avec un avertissement, et les utilisateurs se reconnectent. |

### Changement de mot de passe, confirmation du téléphone, revendications et types de colonnes {#password-change-phone-confirmation-claims-and-column-types}

Ces colonnes et revendications facultatives de `AspNetUsers` sont lues lorsque la source les contient ; une source qui n'en a pas se migre comme avant.

- **`ChangePassword` devient un changement de mot de passe obligatoire.** Un utilisateur dont la colonne `ChangePassword` est positionnée (un `bit`, ou un type entier dont toute valeur non nulle compte comme positionnée ; une colonne absente ou un NULL compte comme non positionné) est migré avec l'indicateur `PasswordChangeRequired`. L'indicateur n'empêche pas le mot de passe de fonctionner, il empêche la session : à la première connexion par mot de passe de l'utilisateur, une fois franchis le mot de passe et toute étape MFA que l'utilisateur possède ou doit configurer, aucune session n'est émise et la connexion répond `403` avec `password_change_required` et un `resetToken` à usage unique, du même type que celui d'un e-mail de mot de passe oublié. L'application de connexion envoie cette réponse vers sa page de réinitialisation (`/reset-password?p=<token>&reason=password_change_required`), qui explique pourquoi l'utilisateur s'y trouve ; définir le nouveau mot de passe à cet endroit efface l'indicateur, et la connexion suivante est tout à fait ordinaire. Seules les connexions par mot de passe sont soumises à ce contrôle : pas celles par SAML, OIDC ou passkey. Voir l'[API d'authentification](auth-api#login).
- **`PhoneNumberConfirmed` est repris** (lu comme `ChangePassword`) et l'API d'administration le renvoie à côté de `phone` : `phoneNumberConfirmed` dans les réponses de lecture, de liste, de recherche, de recherche par e-mail et de mise à jour (voir l'[API d'administration](admin-api#users)). Les jetons et userinfo ne changent pas : `phone_number_verified` n'est pas émis.
- **Tout type de revendication, quelle que soit la casse, `Company` et `Industry` compris.** `Company`, `company` et `COMPANY` renseignent tous le nom de l'entreprise de l'utilisateur, et tout autre type de revendication donne un seul attribut personnalisé, quelle que soit sa casse : `Industry`, `industry` et `INDUSTRY` arrivent comme un seul (sous l'orthographe de la ligne de revendication lue en dernier).
- **Les colonnes d'indicateur illisibles font échouer la passe des utilisateurs.** Une colonne `ChangePassword`, `PhoneNumberConfirmed`, `IsBlocked` ou `IsDeleted` qui n'est ni `bit` ni un type entier fait échouer la passe des utilisateurs et n'écrit aucun utilisateur, plutôt que de migrer les utilisateurs comme si l'indicateur n'était pas positionné.
- **Types de colonnes de la source.** Un `DateCreated` de type `datetimeoffset`, `datetime` ou `datetime2` est lu (`datetime` et `datetime2` ne portent pas de décalage et sont lus en UTC), et une base source créée avec un classement sensible à la casse (par exemple `Latin1_General_100_CS_AS`) se migre sans rien perdre. La suite de tests en migre une de chaque.

### Une adresse e-mail, un utilisateur {#one-email-address-one-user}

Authagonal conserve un utilisateur par adresse e-mail, comparée sans tenir compte de la casse, et une source Duende peut en contenir plusieurs. La passe des utilisateurs attribue l'adresse à l'un d'eux et ignore les autres, avec un avertissement qui nomme les deux identifiants :

1. un utilisateur déjà dans la cible la conserve, sauf si un `Upsert` le déplace vers une autre adresse ;
2. en `CreateOnly`, une ligne déjà dans la cible n'est pas réécrite ; elle ne peut donc pas obtenir une adresse qu'elle n'y détient pas ;
3. sinon, une ligne source non supprimée l'emporte sur une ligne supprimée, puis une non bloquée sur une bloquée, puis l'identifiant le plus petit en ordre ordinal.

Une ligne que la cible refuse est réessayée après les autres, tant que cela permet d'écrire une autre ligne ; en `Upsert`, une adresse qu'un utilisateur a abandonnée parvient ainsi à celui qui l'a maintenant, quel que soit celui écrit en premier. Deux utilisateurs qui ont échangé leurs adresses se bloquent mutuellement ; les deux sont signalés et laissés tels quels.

Pour un utilisateur ignoré sans ligne dans la cible, rien de ce qui dépend de son identifiant n'est écrit (connexions externes, MFA, jetons d'actualisation), et chaque passe compte comme ignoré ce qu'elle a laissé de côté. Un utilisateur ignoré qui a déjà une ligne la conserve telle quelle : rien d'autre de ce que la source dit de cette ligne, désactivation comprise, n'est appliqué, même si ses connexions, facteurs et jetons d'actualisation sont tout de même copiés. L'avertissement le dit. Une ligne ignorée est un avertissement, pas une erreur : l'exécution se termine et la CLI renvoie `0`, lisez donc les avertissements du rapport. Pour donner l'adresse à une autre ligne, corrigez les adresses dans la source (et supprimez de la cible celui qui la détient, s'il y est déjà) puis relancez.

### Utilisateurs à deux facteurs {#two-factor-users}

`TwoFactorEnabled` est reporté en `MfaEnabled`, qu'un facteur puisse être copié ou non. Seules une clé d'authentificateur et les codes de récupération sont migrés, et uniquement pour un utilisateur dont la double authentification est activée : ASP.NET Identity crée la clé à la première visite de sa page de configuration ; quand la double authentification est désactivée, elle n'a donc peut-être jamais été vérifiée, et ni elle ni les codes de récupération ne sont copiés. Dans ASP.NET Identity, une double authentification sans clé d'authentificateur désigne généralement des codes par e-mail ou SMS, qui n'ont rien à copier. Désactiver la MFA pour ces utilisateurs retirerait une protection qu'ils avaient ; elle reste donc activée : à leur prochaine connexion (par mot de passe, ou via une connexion SAML ou OIDC qui impose un défi MFA), il leur est demandé de configurer un facteur avant d'obtenir une session, quelle que soit la `MfaPolicy` du client. D'ici là, leur seul premier facteur décide de qui s'enrôle.

Un utilisateur que l'exécution crée reçoit sa clé d'authentificateur et ses codes de récupération avant sa ligne ; l'exécution peut ainsi écrire dans une cible qui sert déjà des connexions. Le même ordre s'applique lorsqu'un `Upsert` active la MFA pour un utilisateur déjà présent. Si un facteur ne peut pas être enregistré, la ligne n'est pas écrite, la passe des utilisateurs échoue et une nouvelle exécution la termine. Tant que la passe MFA de la fin ne les a pas atteints, un utilisateur qui active la double authentification dans la source pendant que l'exécution lit les utilisateurs peut encore avoir la MFA activée et aucun facteur, tout comme un utilisateur [qu'une exécution antérieure a laissé dans cet état](#before-you-upgrade-finish-an-unfinished-migration).

Une nouvelle exécution en `Upsert` ne désactive pas la MFA d'un utilisateur qui l'a activée avec un facteur confirmé dans la cible, quoi que dise la source. Désactiver la double authentification dans la source après la migration d'un tel utilisateur ne l'atteint donc pas ; réinitialisez-le dans la cible si c'est ce que vous voulez.

**Limite connue : les comptes migrés par une version ou un build antérieur.** Son exécution copiait la clé et les codes de récupération des utilisateurs dont la double authentification était désactivée, et sa réexécution en `Upsert` pouvait désactiver la MFA par-dessus un facteur inscrit dans la cible. Exécuter cette version ne change ni l'un ni l'autre. Les candidats sont les utilisateurs de la source avec `TwoFactorEnabled` à false ; `GET /api/v1/profile/{userId}/mfa` montre celui qui demande attention :

- `enabled` vaut `false` alors que `methods` liste un facteur dont le nom ne finit pas par `(pending)` : la MFA est désactivée avec un facteur enregistré, et un mot de passe seul peut ajouter une méthode de connexion.
- `methods` liste l'id `duende-totp` ou `duende-rc-{n}` : la clé de la source ou un code de récupération est sur le compte, et sera accepté comme second facteur dès que la MFA est activée.

`DELETE /api/v1/profile/{userId}/mfa` retire tous les facteurs, désactive la MFA et met fin aux sessions de l'utilisateur ; sous une politique `Required`, il s'inscrit à nouveau à sa prochaine connexion. `DELETE /api/v1/profile/{userId}/mfa/{credentialId}` en retire un.

L'exécution avertit en indiquant le nombre d'utilisateurs qu'elle reprend avec la MFA activée et aucun facteur (une configuration de facteur jamais terminée ne compte pas comme facteur) et les identifiants des 20 premiers (dans l'ordre des identifiants), afin que vous puissiez les prévenir à l'avance ou les réinitialiser.

## Options {#options}

| Option | Valeur par défaut | Description |
|---|---|---|
| `Enabled` | `false` | Interrupteur général de l'exécuteur hébergé |
| `DryRun` | `false` | Parcourt la source et produit le rapport de validation complet (jeu de caractères et longueur des identifiants, e-mails en double, inventaire des tables et colonnes, décomptes par passe) sans rien écrire. Ses décomptes d'utilisateurs et de connexions externes et ses avertissements de collision sont ceux d'une exécution réelle sur la cible en l'état, à une exception près : une exécution à blanc ne répare aucun index ; lorsqu'un utilisateur de la cible qui n'est pas indexé par e-mail partage une adresse, elle peut donc désigner l'autre comme gagnant |
| `Version` | `"1"` | Marqueur d'exécution. Incrémentez-le pour relancer un balayage différentiel. Seul un marqueur `Completed` non `DryRun` empêche une nouvelle exécution |
| `UsersMode` | `CreateOnly` | `CreateOnly` ignore les utilisateurs existants ; `Upsert` les écrase. **N'utilisez jamais `Upsert` après la bascule** : la source est écrite par-dessus ce qui a changé ici depuis (mots de passe, verrouillages, désactivations, tampon de sécurité, champs du profil). La MFA reste activée pour un utilisateur qui a ici un facteur confirmé. [Ce qui est écrasé](#what-an-upsert-rerun-overwrites). |
| `MigrateClients` | `true` | Migre les clients OAuth. Les clients issus de la configuration l'emportent toujours et les clients existants sont ignorés |
| `MigrateRefreshTokens` | `false` | Inclut les jetons d'actualisation actifs. Exige `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | Affirme que la colonne source `PersistedGrants.Key` contient les identifiants de jeton tels quels. Ne vaut true que pour un fork doté d'un stockage d'octrois personnalisé |
| `Source:ConnectionString` | *(aucune)* | Connexion SQL Server de la source Duende |
| `MaxDegreeOfParallelism` | `32` | Concurrence d'écriture bornée pour les passes à fort volume (utilisateurs, connexions externes, MFA, jetons d'actualisation). Réduisez-la pour les comptes modestes ou sujets à la limitation de débit ; `1` est entièrement séquentiel |
| `LeaseWaitMinutes` | `10` | Exécuteur hébergé : cesse d'attendre le rôle de leader du cluster après ce délai ; un redémarrage ultérieur réessaie |
| `StartupDelaySeconds` | `30` | Exécuteur hébergé : délai avant le lancement, afin que les services d'initialisation terminent et que le démarrage ne soit pas bloqué |

## Idempotence et balayages différentiels {#idempotency--delta-sweeps}

Chaque passe est idempotente (ignorée si l'élément existe, identifiants MFA déterministes) ; la migration peut donc être relancée sans risque. Une exécution arrêtée entre l'écriture de la ligne d'un utilisateur et celle de son index d'e-mail laisse cet utilisateur introuvable par e-mail jusqu'à l'exécution suivante, qui l'indexe.
Exécutez-la plusieurs jours avant la bascule, puis incrémentez `Version` pour un dernier balayage différentiel peu avant la bascule, afin de récupérer
les utilisateurs inscrits entre-temps. Les enregistrements existants sont ignorés (ou mis à jour en mode `Upsert`), jamais dupliqués.

N'exécutez qu'une migration à la fois : ni la CLI à côté de l'exécuteur hébergé, ni deux exécutions de la CLI. Une exécution qui constate qu'une autre vient d'écrire la ligne d'un utilisateur reprend les facteurs qu'elle avait écrits pour cet utilisateur, qui sont aussi ceux de l'autre exécution. Sa passe MFA les recopie, mais si sa passe des utilisateurs échoue, l'utilisateur reste avec la MFA activée et aucun facteur.

### Ce qu'une nouvelle exécution en `Upsert` écrase {#what-an-upsert-rerun-overwrites}

Pour un utilisateur déjà dans la cible, une nouvelle exécution en `Upsert` remplace l'enregistrement de l'utilisateur par un enregistrement construit à partir de la source. Rien n'est fusionné : tout ce qui a été modifié ici depuis est perdu.

- **Mot de passe** : l'empreinte de la source. Un mot de passe défini ou réinitialisé ici disparaît, et un utilisateur sans mot de passe dans la source n'en a plus. Un changement de mot de passe ou de revendications encore en attente de la confirmation de l'adresse est abandonné.
- **Tampon de sécurité** : celui de la source, ou un nouveau là où la source n'en a pas.
- **Verrouillage et échecs** : la fin du verrouillage, son applicabilité et le nombre de connexions échouées sont ceux de la source ; un verrouillage posé ici est donc levé.
- **La désactivation est annulée** : l'utilisateur est actif sauf si la source a `IsBlocked` ou `IsDeleted` positionné pour lui.
- **La suppression par SCIM est annulée** : la marque de suppression est effacée, ainsi que l'identifiant externe et l'indication du client SCIM qui a créé l'utilisateur ; ce client ne le voit donc plus sur les points de terminaison SCIM à l'échelle du locataire.
- **E-mail et sa confirmation** : l'adresse et `EmailConfirmed` de la source. Un compte qui attend qu'une [adresse changée](scim#a-change-of-address) par un annuaire soit prouvée attend toujours, sauf si la source a la dernière adresse pour laquelle il a été prouvé.
- **Champs de profil** : prénom, nom, société, identifiant d'organisation et attributs personnalisés sont ceux des colonnes et revendications de la source ; un attribut ajouté ici est donc retiré. Le téléphone, sa confirmation et le changement de mot de passe obligatoire sont aussi ceux de la source. La langue (locale) et l'heure de dernière connexion sont effacées, et la date de création est le `DateCreated` de la source, ou l'heure de l'exécution.
- **Rôles** : ceux de `AspNetUserRoles` dans la source. Un rôle accordé ici est retiré, et un rôle retiré ici revient.
- **Une réinitialisation de la MFA est annulée** : pour un utilisateur dont la double authentification est activée dans la source et qui n'a enregistré ici aucun facteur depuis la réinitialisation, la clé d'authentificateur et les codes de récupération de la source sont réécrits et la MFA est activée. Un code de récupération déjà utilisé ici fonctionne de nouveau.

La MFA reste activée pour un utilisateur qui a ici un facteur confirmé, les connexions externes ajoutées ici restent, et l'exécution n'écrit pas les appartenances aux organisations.

Une nouvelle exécution en `CreateOnly` après une telle réinitialisation réécrit elle aussi ces facteurs, mais laisse la MFA désactivée, et la configuration d'une application d'authentification reçoit alors la réponse `409`. Réinitialisez de nouveau l'utilisateur pour les retirer.

Un utilisateur supprimé ici n'est plus dans la cible ; une nouvelle exécution, dans l'un ou l'autre mode, le recrée donc.

**Ne relancez pas la migration après la mise en production.** S'il le faut, désactivez d'abord dans la source les utilisateurs désactivés ou supprimés ici : positionnez `IsBlocked` ou `IsDeleted` si la source a ces colonnes, ou retirez-les de la source, ce qui laisse leur enregistrement ici tel quel.

## Ce qui n'est PAS migré {#what-is-not-migrated}

- **Les jetons d'actualisation actifs, avec un Duende standard.** Le `DefaultGrantStore` de Duende ne conserve jamais
  l'identifiant d'un jeton d'actualisation : `PersistedGrants.Key` contient `base64(SHA-256(handle + ":" + grantType))`, et
  l'identifiant présenté est de nouveau haché lors de la recherche. L'identifiant ne peut donc pas être retrouvé à partir de la
  base de données source, et les lignes migrées seraient définitivement inutilisables, ce qui est pire que de ne pas
  migrer : le rapport les compte comme créées et la panne ne se manifeste qu'à la première
  actualisation de jeton après la bascule. Prévoyez la bascule en comptant sur une reconnexion, ou exécutez une couche de double lecture pendant
  la période de transition. `SourceGrantKeysAreUnhashed` n'existe que pour un fork dont le stockage d'octrois
  conserve les identifiants tels quels, et un tel fork doit aussi se charger de convertir `PersistedGrants.Data` de la
  forme `RefreshToken` de Duende vers `RefreshTokenData`.
- **Jetons et groupes SCIM**, **provisionnements d'utilisateurs** : aucun équivalent dans Duende ; ils démarrent vides. Si votre application détient déjà les personnes migrées, elle doit répondre à `/try` pour elles avec `alreadyExists: true`, faute de quoi un premier provisionnement en échec supprime leur compte d'application (voir [Applications que l'utilisateur avait déjà](provisioning#apps-the-user-already-had)).
- **Clés de signature** : non automatisé. Pour que les jetons existants restent valides après la bascule, exportez la clé
  de signature RSA de Duende et importez-la dans la table `SigningKeys` peu avant la bascule.

## Stratégie de bascule {#cutover-strategy}

Vous mettez à niveau un déploiement où une exécution de migration antérieure n'a pas fini ? Lisez d'abord [Avant la mise à niveau](#before-you-upgrade-finish-an-unfinished-migration).

1. Déployez en mode inactif (`Enabled=false`).
2. `Enabled=true, DryRun=true` → redémarrage → examinez le rapport sur `/admin/migration/status`.
3. `DryRun=false` → redémarrage → vérifiez que le marqueur est `Completed` et testez quelques connexions.
4. Incrémentez `Version` pour le dernier balayage différentiel, puis faites pointer les clients et les BFF vers Authagonal. **Attendez-vous à une
   reconnexion forcée**, voir ci-dessus.
5. Surveillez ; retour arrière = faire de nouveau pointer vers le déploiement Duende, resté intact.

## Import d'utilisateurs NDJSON {#ndjson-user-import}

Une seconde source d'import, indépendante, dans le même paquet `Authagonal.Migration` : un fichier NDJSON plat
(un objet JSON par ligne) au lieu d'une connexion à une base de données active, et uniquement des utilisateurs, sans clients, rôles,
scopes ni configuration de fédération. Elle est conçue pour migrer la table d'utilisateurs propre à une application existante (un stockage
ASP.NET Identity fait maison, une table Rails/Devise exportée en bcrypt, une application Node en scrypt, ...), de sorte que les utilisateurs
continuent de se connecter avec leur ancien mot de passe, qui est rehaché de façon transparente en PBKDF2 natif à leur
prochaine connexion réussie : le même rehachage différé que celui sur lequel repose l'importateur Duende ci-dessus.

### Schéma des enregistrements {#record-schema}

Un objet JSON par ligne. `email` est le seul champ obligatoire ; tous les autres sont facultatifs. **Un champ de premier
niveau inconnu fait échouer la ligne** (strict par défaut), sauf si `--AllowUnknownFields true` est passé.

| Champ | Type | Remarques |
|---|---|---|
| `email` | string | Obligatoire. Doit être une adresse e-mail plausible. Clé de dédoublonnage insensible à la casse. |
| `username` | string | Aucune colonne `AuthUser` dédiée ; stocké dans `CustomAttributes["username"]`. |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | Aucune colonne dédiée ; stocké dans `CustomAttributes["displayName"]`. |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`. Vaut `false` par défaut en cas d'absence. |
| `passwordHash` | string | → `AuthUser.PasswordHash`, stocké **tel quel**. Tout format que `PasswordHasher` reconnaît à la connexion (bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`, ASP.NET Identity V3, scrypt `$s2$`) est vérifié sans modification, puis converti en PBKDF2 natif. Aucun contrôle au-delà de la non-vacuité : un hachage mal formé échoue simplement à la vérification lors de la connexion, comme il le ferait hors migration. Omettez-le pour les utilisateurs uniquement SSO ou sans mot de passe. |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | Fusionné dans `AuthUser.CustomAttributes` |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`. Actif par défaut en cas d'absence. Désactiver un compte existant met aussi fin aux liens qui lui ont été envoyés, voir ci-dessous. |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`. Vaut par défaut l'heure de l'import en cas d'absence. |
| `externalId` | string | → `AuthUser.ExternalId`, le même champ que celui où l'importateur Duende place l'identifiant utilisateur de la base de données source. |

Quand `--OnDuplicate update` désactive un compte actif (`"disabled": true`), les liens de réinitialisation de mot de passe,
d'invitation et de vérification d'e-mail qui lui ont été envoyés cessent de fonctionner, et restent morts si le compte est
réactivé : l'import donne au compte un nouveau tampon de sécurité et supprime ses grants de réinitialisation et
d'invitation. Réimporter le même enregistrement ne change ni l'un ni l'autre. Seuls les liens prennent fin ; contrairement
à une désactivation par un administrateur, l'import ne révoque pas les autres grants du compte, tels que les jetons
d'actualisation.

Exemple de fichier (5 lignes) :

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

Même cible (Azure Table Storage) et même garde-fou sur les données personnelles en clair que la CLI Duende ci-dessus : cette source écrit
les lignes `AuthUser` directement dans Table Storage, sans `IFieldCipher`/`IIndexTokenizer` enregistré par un hôte ;
elle refuse donc de s'exécuter tant que `--AllowPlaintextPii true` ne confirme pas que la cible n'a configuré ni l'un ni l'autre (ou bien
branchez `NdjsonUserImportEngine` dans le conteneur d'injection de dépendances de l'hôte, où ces points d'extension sont résolus).
Contrairement à la CLI Duende, il n'existe pas de garde-fou `--AllowPlaintextSecrets` : cette source n'écrit jamais de graines TOTP
ni de secrets de clients OAuth, seulement des champs de profil utilisateur et un hachage de mot de passe stocké tel quel.

### Options {#options-1}

| Option | Valeur par défaut | Description |
|---|---|---|
| `--Input` | *(obligatoire)* | Chemin du fichier NDJSON |
| `--Target:ConnectionString` | *(obligatoire)* | Chaîne de connexion Azure Table Storage |
| `--DryRun` | `false` | Analyse et valide chaque ligne, résout les doublons par rapport à la cible et produit le rapport complet, sans rien écrire |
| `--OnDuplicate` | `skip` | Traitement d'une ligne dont l'e-mail (insensible à la casse) correspond déjà à un utilisateur existant : `skip` (le laisser intact, idempotent), `update` (fusionner les champs présents de la ligne dans l'utilisateur existant) ou `fail` (interrompre immédiatement l'exécution) |
| `--BatchSize` | `500` | Nombre de lignes entre deux messages de progression dans le journal. Ce n'est pas un mécanisme d'écriture par lots : `IUserStore` n'a pas d'API d'écriture en masse, donc chaque import ou mise à jour reste un appel au stockage |
| `--AllowUnknownFields` | `false` | Accepte et ignore les propriétés JSON de premier niveau absentes du schéma ci-dessus, au lieu de faire échouer la ligne |
| `--ContinueOnError` | `false` | Termine avec le code 0 même si une ou plusieurs lignes n'ont pas pu être analysées ou validées. Ne s'applique pas à `--OnDuplicate fail`, qui interrompt toujours l'exécution, quelle que soit la valeur de cette option |

### Rapport de synthèse et codes de sortie {#summary-output--exit-codes}

Le rapport est affiché en JSON : `TotalLines`, `Imported`, `Updated`, `Skipped`, `Failed` et les 20 premiers
`Failures` (`LineNumber` + `Reason`). Les lignes vides ne sont comptées nulle part. Codes de sortie :

- `0` : succès (ou `--ContinueOnError true` avec une ou plusieurs lignes en échec)
- `1` : une ou plusieurs lignes n'ont pas pu être analysées ou validées, et `--ContinueOnError` n'était pas défini
- `2` : l'exécution a été interrompue : `--OnDuplicate fail` a rencontré un e-mail existant

Une option obligatoire manquante ou un argument que l'outil ne comprend pas le fait aussi se terminer avec le code `1`, avant toute connexion.

### Idempotence {#idempotency}

Avec la valeur par défaut `--OnDuplicate skip`, relancer l'import avec un fichier inchangé n'a aucun effet la seconde fois :
chaque ligne dont l'e-mail existe déjà est comptée comme ignorée et rien n'est écrit. `update` peut lui aussi être relancé
sans risque (il réapplique toujours les mêmes champs) ; `fail` est destiné à un import ponctuel qui ne doit jamais
entrer silencieusement en collision avec des comptes existants.

### Ce qui n'est PAS importé {#what-is-not-imported}

- **Rôles, scopes, clients OAuth, configuration de fédération.** Cette source ne concerne que les utilisateurs : voir l'importateur
  Duende ci-dessus si vous en avez aussi besoin.
- **Identifiants MFA, connexions externes.** Ils ne font pas partie du schéma ; ajoutez-les via les parcours standard de configuration MFA
  ou de SSO après l'import.

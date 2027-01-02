---
layout: default
title: Organisations
locale: fr
nav_order: 14
---

# Organisations

Une organisation est un client à l'intérieur de votre locataire. Un même déploiement peut en servir un grand nombre : chacune a sa propre identité, ses propres membres et son propre `org_id` dans les jetons que reçoivent vos applications.

## Vue d'ensemble {#overview}

Avant les organisations, un enregistrement d'utilisateur portait une chaîne `OrganizationId` (écrite par le provisionnement TCC ou par la liaison d'un jeton SCIM), et cette chaîne était émise sous forme de revendication `org_id`. Il n'existait aucun endroit où dire ce qu'*était* l'organisation, qui en faisait partie, ni même s'il était possible de s'authentifier en son nom.

Une `Organization` lui donne un enregistrement : un identifiant opaque immuable, un slug immuable unique dans le locataire, un nom d'affichage, un indicateur d'activation, un ensemble de métadonnées et une surcharge de personnalisation. Une `OrganizationMembership` enregistre qui en fait partie, et c'est elle qui autorise réellement l'émission d'un jeton pour cette organisation.

**À quoi cela sert.** Un éditeur de logiciels dont le produit est déployé client par client (une instance d'application, une base de données, déterminée par le nom d'hôte) enregistre un locataire et une organisation par client. Son application lit `org_id` dans le jeton d'accès et refuse tout ce qui ne correspond pas à l'instance qu'elle sert. La décision de routage que l'application prenait elle-même est désormais prise par le serveur d'autorisation, et prouvée par une revendication signée.

**Le locataire reste la frontière d'isolation.** Une clé de signature, un émetteur, un store d'utilisateurs. Une organisation partitionne l'identité *à l'intérieur* de cette frontière ; elle n'en crée pas une seconde. Deux organisations d'un même locataire partagent un annuaire d'utilisateurs, et un utilisateur peut appartenir à plusieurs d'entre elles.

**Pas encore pris en charge :**

- **Pas de sélecteur d'organisation.** Un utilisateur qui appartient à plusieurs organisations, sur une requête qui n'en désigne aucune, reçoit `account_selection_required`, une erreur que la partie de confiance peut traiter en réessayant avec un paramètre. Il n'existe aucun écran hébergé qui lui demande de choisir.
- **Pas d'administration déléguée des organisations.** Aucune permission ne permet à l'administrateur propre d'un client de gérer ses membres.

## Créer une organisation {#creating-an-organization}

Les organisations sont stockées via `IOrganizationStore`. Une implémentation durable est nécessaire avant de pouvoir en créer. L'implémentation intégrée par défaut est vide et en lecture seule, et refuse les écritures avec un message qui nomme l'enregistrement manquant. C'est délibéré : les enregistrements d'organisation décident de l'émission des jetons, et un dictionnaire local au processus continuerait d'émettre des jetons sur chaque nœud qui n'aurait pas vu une révocation.

Un stockage d'organisations personnalisé doit conserver `Organization.SignInRules`, `Organization.Scim` et `Organization.DomainsCheckedAt` et, pour chaque domaine, `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`. Un stockage d'appartenances personnalisé doit conserver `GroupRoles` et `NeverAdmitted` d'une appartenance et la totalité de son lien `Scim`, dont `TurnedOff` et `RefusedUserName`. Un stockage de jetons SCIM personnalisé doit conserver `ScimToken.OrganizationScoped` : un jeton limité à l'organisation relu sans lui est refusé avec `401`. Un stockage de groupes SCIM personnalisé doit définir un nouveau `ScimGroup.WriteId` à chaque écriture, et le conserver ainsi que `ScimGroup.Unconfirmed`.

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` doit correspondre à `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$` : de 1 à 64 caractères parmi les lettres minuscules, les chiffres et les tirets intérieurs, sans tiret au début ni à la fin. En minuscules, parce que le paramètre `organization` est mis en minuscules avant la recherche par slug : un slug en majuscules serait une valeur qu'aucune requête ne pourrait jamais résoudre.

`Slug` doit être unique dans le locataire, et **identifiants et slugs partagent un même espace de noms** : un store rejette un upsert dont le slug est déjà détenu par une autre organisation, et de même un upsert dont le slug est égal à l'identifiant d'une autre organisation, ou dont l'identifiant est égal au slug d'une autre. Deux enregistrements répondant à une même valeur feraient que le paramètre `organization` désigne une organisation alors que chaque identifiant stocké en désigne une autre.

`Id` doit correspondre à `^[A-Za-z0-9._~-]{1,200}$` : la même forme que le paramètre `organization`, de sorte que tout identifiant peut toujours être envoyé comme valeur de ce paramètre. Un identifiant hors de cette forme est un identifiant qu'aucune requête ne peut sélectionner, et un client restreint à un tel identifiant refuserait toutes les requêtes.

`Id` **devrait** aussi contenir au moins un caractère interdit dans un slug : une lettre majuscule, `.`, `_` ou `~`. Identifiants et slugs partagent un même espace de recherche, et une valeur entièrement en minuscules est résolue d'abord comme slug : un identifiant qui a lui-même la forme d'un slug pourrait plus tard être refusé à la création parce que quelqu'un aurait pris ce slug, alors qu'un identifiant portant un caractère hors slug ne peut jamais l'être. La forme recommandée pour les nouveaux identifiants est une valeur opaque préfixée par `org_` (`org_7f3a9c`) : `_` n'est pas autorisé dans un slug, le préfixe suffit donc à le garantir. Aucune convention n'est imposée, et les valeurs déjà présentes dans le champ sont arbitraires : elles proviennent de la réponse `/try` TCC d'une application en aval (`TccProvisioningOrchestrator`) ou de la liaison d'un jeton SCIM par un opérateur (`ScimToken.OrganizationId`, apposée sur les nouveaux utilisateurs par `ScimUserEndpoints`).

`Id` comme `Slug` sont immuables en pratique. Les parties de confiance les comparent à l'instance qu'elles servent et les codent en dur : changer l'un ou l'autre provoque une panne sans message d'erreur. `DisplayName` est librement modifiable, et c'est ce qu'affiche un écran.

## Accorder une appartenance {#granting-membership}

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

`Status` vaut `invited`, `active` ou `suspended`. **Seul `active` autorise l'émission de jetons.** L'`OrganizationId` propre au compte ne vient pas d'une appartenance, et une appartenance `invited` ne lui retire rien : une personne invitée dont le compte désigne déjà l'organisation reçoit toujours `org_id` (règle 5 plus bas). Suspendre plutôt que supprimer conserve la trace de qui a invité qui. Une quatrième valeur, `removed`, n'est écrite que par un [`DELETE` SCIM](scim#accounts-and-active) de l'annuaire d'une organisation, là où supprimer la ligne ne tiendrait pas la personne à l'écart. Ce n'est pas une appartenance : l'API des membres et SCIM ne la montrent pas, et ajouter la personne par l'une ou l'autre écrit une ligne neuve à sa place. Un hôte qui lit lui-même `IOrganizationMembershipStore` voit ces lignes et doit les ignorer. Un `DELETE` d'un administrateur sur une ligne `removed` par l'API des membres répond `204` et lève le blocage de l'annuaire : avec l'appartenance automatique activée, une personne qui remplit les conditions redevient membre à son prochain jeton. Aucune route ne liste ces lignes.

### Invitations {#invitations}

Une ligne `invited` porte `InvitedByUserId`, `InvitedAt` et les rôles proposés à la personne invitée. L'API d'administration en écrit une lorsqu'elle invite quelqu'un dans une organisation ([Inviter des personnes](#inviting-people)), et un hôte peut aussi en écrire une de lui-même. La bibliothèque promeut la ligne en `active` (en conservant les rôles, l'auteur de l'invitation et son horodatage, et en renseignant `JoinedAt`) dans trois cas :

- **À l'acceptation de l'invitation.** Définir un mot de passe via le lien d'invitation confirme l'adresse, et le hook d'activation de la bibliothèque fait passer en `active` chaque appartenance `invited` de cet utilisateur et écrit `organization.member.joined`.
- **Connexion via une connexion SAML ou OIDC limitée à une organisation.** Le fait que l'IdP propre de l'organisation se porte garant de la personne vaut acceptation de l'invitation (`FederatedOrganizationBinding`, 0.30.2). Sans cela, une personne invitée qui ne se connecte jamais que par SSO se verrait refuser un jeton par le contrôle d'appartenance.
- **Appartenance automatique** (ci-dessous), lorsque l'utilisateur remplit les conditions. Elle ne renseigne `JoinedAt` qu'à une connexion de la personne elle-même.

Un [annuaire](scim#changing-people) ne déplace l'adresse d'une personne que si elle n'a aucune **invitation ouverte**, d'aucune organisation. Une invitation est ouverte depuis l'invitation jusqu'à ce que la personne l'accepte, et elle est close par :

- la personne qui suit un lien envoyé par e-mail (confirmation d'adresse, réinitialisation du mot de passe ou invitation) : toutes les invitations ouvertes du compte ;
- une connexion par la connexion SAML ou OIDC de l'organisation elle-même : celle de cette organisation ;
- une connexion de la personne au cours de laquelle l'[appartenance automatique](#verified-domains-and-automatic-membership) l'admet, ou la trouve déjà membre actif : celle de cette organisation ;
- un administrateur qui ajoute le membre en `active` ou le passe à `active` : celle de cette organisation.

Rien de ce que fait un annuaire n'en clôt une (création, `active: true`, `PUT`, `PATCH`), et pas davantage le retrait du membre (par un annuaire ou un administrateur), ni son nouvel ajout. Tant qu'elle est ouverte, l'adhésion est `invited`, ou porte `InvitedAt` sans `JoinedAt`. Un administrateur qui remet à `invited` un membre qui avait accepté en ouvre une nouvelle. `JoinedAt` est vidé pour cela. Modifier une adhésion n'enregistre rien sur l'adresse : qu'un nouvel envoi de l'invitation conserve son mot de passe, ses facteurs et ses connexions externes dépend donc de l'acceptation enregistrée pour son adresse (voir plus bas). Quand disparaît une adhésion dont l'invitation est ouverte, le compte le note dans l'attribut `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}`. La suppression de l'organisation laisse elle aussi son invitation ouverte, à une exception près, pour une ligne d'adhésion encore présente à la suppression de l'organisation : lorsque le compte porte une acceptation pour son adresse actuelle, ou que l'annuaire d'une organisation a créé le compte et y est toujours lié, aucune note n'est écrite, une note antérieure de cette organisation est retirée et cette invitation n'est plus ouverte. S'il ne reste aucune ligne, la note laissée par un retrait antérieur est conservée. Certains comptes sont déjà en service : un compte portant une acceptation pour son adresse actuelle, un compte qui s'est déjà connecté (une connexion enregistrée ou une connexion externe liée), ou un compte que l'annuaire d'une organisation a créé et auquel il est toujours lié. Pour un tel compte, une note concernant une organisation supprimée depuis ne compte plus comme une invitation ouverte : elle n'empêche donc pas un annuaire de changer l'adresse. Pour tout autre compte, elle compte toujours. S'il n'y reste plus de place pour cette note et qu'aucune adhésion retirée n'est conservée, la trace disparaît avec l'adhésion. Un compte note au plus 20 organisations : s'il note déjà des invitations ouvertes de 20 autres, celle qui est notée depuis le plus longtemps est abandonnée pour faire place à la nouvelle.

Une ligne `suspended` ou `removed` conserve son statut dans tous ces cas : l'acceptation y renseigne `JoinedAt` et ne change rien d'autre.

### Domaines vérifiés et appartenance automatique {#verified-domains-and-automatic-membership}

`Organization.Domains` contient les domaines de messagerie que l'organisation a revendiqués, chacun sous la forme `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`, ainsi que les données tenues par la [revérification](#re-checking-a-verified-domain) (`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`). La date à laquelle la revérification a interrogé pour la dernière fois les revendications saines est une seule date pour toute l'organisation, `Organization.DomainsCheckedAt`. `Domain` est stocké en minuscules, sans espaces ni point final. L'API d'administration enregistre le domaine revendiqué, prouve le contrôle par un enregistrement DNS TXT portant `VerificationToken` et renseigne `VerifiedAt` ([Vérification des domaines](#domain-verification)). L'enregistrement doit rester publié, car il est [revérifié](#re-checking-a-verified-domain). Un hôte qui a sa propre vérification peut enregistrer le domaine comme vérifié avec `"verified": true`, ce qui renseigne `VerifiedAt` sans contrôle DNS et ne conserve aucun `VerificationToken` : aucun enregistrement n'est donc recherché. Un hôte qui renseigne lui-même `VerifiedAt` laisse `VerificationToken` vide pour la même raison.

`Organization.AllowAutoMembership` (désactivé par défaut) permet à un utilisateur de rejoindre l'organisation sans invitation. Lorsque l'organisation est sélectionnée **explicitement** (un octroi de rafraîchissement transmis, le paramètre `organization`, une connexion limitée à une organisation, ou un client restreint exactement à cette organisation) et que l'utilisateur n'a pas d'appartenance active, il en devient membre si **toutes** ces conditions sont réunies :

- l'organisation est activée et `AllowAutoMembership` est activé,
- `AuthUser.EmailConfirmed` vaut true,
- la partie de l'adresse e-mail qui suit le dernier `@`, mise en minuscules, est **exactement** égale à un domaine dont `VerifiedAt` est renseigné et `LapsedAt` ne l'est pas. Un `acme.com` vérifié n'admet pas `user@eu.acme.com`.

`EmailConfirmed` compte quels que soient la manière et le moment de la confirmation de l'adresse : un compte confirmé plus tôt, y compris par une connexion passant par une autre connexion avant que l'organisation ne vérifie le domaine, remplit la condition.

Une ligne absente est créée `active` sans rôle ; une ligne `invited` est promue ; une ligne `suspended` ou `removed` n'est jamais touchée. Cela s'applique à l'autorisation et à chaque rafraîchissement : tant que l'indicateur est activé, supprimer la ligne d'un membre qui remplit les conditions ne l'exclut pas (il revient à son prochain jeton) ; suspendez-le plutôt. Une organisation héritée uniquement de `AuthUser.OrganizationId` ne donne jamais lieu à une appartenance automatique. Chaque appartenance automatique est journalisée au niveau Information.

À une connexion de la personne elle-même (autorisation, ou appareil qu'elle approuve), ceci accepte son [invitation](#invitations) à l'organisation, même lorsque la ligne est déjà `active`. Un rafraîchissement et un jeton demandé par un administrateur ne connectent personne : une ligne `invited` est tout de même promue, sans `JoinedAt`, et l'invitation reste ouverte jusqu'à ce que la personne se connecte.

### Appartenance issue d'un jeton SCIM {#membership-from-a-scim-token}

Un jeton SCIM émis avec `organizationId` appose cette valeur comme `org_id` sur chaque utilisateur qu'il crée. `POST /api/v1/scim/tokens` rejette par `400 unknown_organization` un `organizationId` qui ne désigne aucune organisation (par `400 invalid_request` un identifiant mal formé), comme le fait une connexion SSO, de sorte qu'un jeton émis via l'API d'administration ne porte jamais une étiquette qu'aucune organisation ne mentionne. Lorsque l'identifiant désigne une organisation, la création écrit aussi une appartenance `active` sans rôle et journalise `scim.organization_member_added`. Un jeton qui porte déjà un identifiant ne désignant rien reste une simple étiquette. À la création uniquement : une synchronisation ultérieure ne réétiquette ni n'ajoute de membres. Voir [SCIM](scim#tagging-a-connectors-users-with-an-organization).

Un tel jeton n'est pas limité à l'organisation. Un identifiant [limité à une organisation](scim#organization-scoped-scim) l'est, et provisionne ses membres et ses groupes.

### Lister et supprimer {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` et `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` renvoient une page (`Items` et un `NextCursor` opaque, null sur la dernière page). `limit` est ramené dans la plage 1..200, et un curseur mal formé lève une `ArgumentException`. Le curseur repose sur un jeu de clés : une ligne ajoutée ou supprimée entre deux lectures ne décale ni ne répète jamais une page. Les deux méthodes ont des implémentations par défaut fondées sur les listes non paginées, de sorte qu'un store personnalisé continue de compiler ; les stores Azure Table les surchargent avec une requête par plage côté serveur.

Supprimer un utilisateur via le `DELETE /api/v1/profile/{userId}` d'administration, le `DELETE /scim/v2/Users/{id}` SCIM d'un jeton limité à un client ou le chemin de récupération SCIM supprime aussi toutes ses appartenances (`AccountArtefactPurge.PurgeAsync` avec un `IOrganizationMembershipStore` ; la surcharge à trois stores n'en purge aucune). Un hôte doté de son propre chemin de suppression doit lui aussi passer le store des appartenances, faute de quoi les organisations continuent de lister le membre supprimé.

## Administrer les organisations par HTTP {#administering-over-http}

L'API d'administration (`AdminApi:Enabled`, portée d'administration) gère les organisations, les appartenances, les domaines et les invitations. La page [API d'administration](admin-api#organizations) donne chaque requête, chaque statut de succès et chaque code d'erreur ; en bref :

| Routes | Rôle |
|---|---|
| `GET /api/v1/organizations`, `POST /api/v1/organizations` | Lister (paginé) et créer |
| `GET /api/v1/organizations/{idOrSlug}`, `PUT /api/v1/organizations/{id}`, `DELETE /api/v1/organizations/{id}` | Lire, mettre à jour, supprimer (les membres, les groupes SCIM de l'organisation et ses jetons SCIM limités à l'organisation sont supprimés avec elle) |
| `GET /api/v1/organizations/{id}/members`, `POST /api/v1/organizations/{id}/members`, `PUT /api/v1/organizations/{id}/members/{userId}`, `DELETE /api/v1/organizations/{id}/members/{userId}` | Lister, ajouter, modifier le statut et les rôles, retirer |
| `POST /api/v1/organizations/{id}/domains`, `POST /api/v1/organizations/{id}/domains/{domain}/verify`, `DELETE /api/v1/organizations/{id}/domains/{domain}` | Revendiquer, prouver et libérer un domaine de messagerie |
| `GET /api/v1/organizations/{id}/events` | Les [événements](#organization-events) enregistrés de l'organisation, du plus récent au plus ancien (404 tant que les événements ne sont pas activés) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | Lire, définir et supprimer les règles de connexion de l'organisation |
| `GET /api/v1/organizations/{id}/scim`, `PUT /api/v1/organizations/{id}/scim`, `DELETE /api/v1/organizations/{id}/scim` | Lire, définir et supprimer les [paramètres SCIM](admin-api#scim-settings) de l'organisation |
| `POST /api/v1/organizations/backfill` | Transformer les anciennes valeurs de `OrganizationId` en organisations |
| `GET /api/v1/profile/{userId}/organizations` | Les organisations auxquelles appartient un utilisateur |
| `POST /api/v1/profile/invite`, `POST /api/v1/profile/{userId}/resend-invite` | Inviter quelqu'un par e-mail, renvoyer l'invitation |

Avec les magasins SQL, DynamoDB et Azure Table de la bibliothèque, une mise à jour qui chevauche la suppression de l'organisation répond `404 organization_not_found` : elle ne réécrit pas l'organisation.

Une organisation supprimée pendant qu'on lui ajoute quelqu'un ne garde personne. L'API des membres, une invitation, une création SCIM, l'appartenance automatique, la connexion SSO propre à l'organisation et le rattrapage (backfill) relisent chacun l'organisation une fois la ligne écrite, et reprennent la ligne lorsqu'elle a disparu. L'API des membres et une invitation répondent alors `404 organization_not_found`, et l'invitation retire le compte qu'elle a créé. L'annuaire d'une organisation reçoit `404`. Lorsque l'appartenance automatique était en train de faire adhérer quelqu'un, la requête reçoit la même réponse que pour une organisation qui n'existe pas. La création SCIM d'un jeton limité à un client crée quand même le compte, sans l'organisation. Le rattrapage ne compte pas l'appartenance. Une connexion par la connexion propre à l'organisation aboutit, mais la session reste liée à cette organisation : l'autorisation la refuse avec `access_denied`, comme pour toute session dont l'organisation de la connexion a disparu. Il en va de même pour une connexion qui désigne encore une organisation supprimée auparavant, ce qui ne laisse pas non plus d'appartenance.

Un échec répond `{ "error": "<code>", "error_description": "..." }` avec `400` (entrée invalide), `404` (introuvable), `409` (conflit) ou `502` (`invite_email_failed`). Une organisation est un seul élément stocké, domaines, métadonnées et branding compris ; une organisation plus grande que ce que contient le fournisseur de stockage (sur Azure Tables, 64 Kio dans une propriété ou 1 Mio au total ; sur DynamoDB, 400 Ko) donne donc `400 organization_too_large`.

## Vérification des domaines {#domain-verification}

`POST /api/v1/organizations/{id}/domains` avec `{ "domain": "acme.com" }` revendique le domaine, non vérifié, et répond `201` avec l'enregistrement à publier : `recordName` (`_authagonal-org.acme.com`) et `recordValue` (`authagonal-org-verify=<token>`). Le jeton est composé de 256 bits aléatoires, un par revendication. Publiez un enregistrement TXT portant ce nom et exactement cette valeur, puis appelez `POST /api/v1/organizations/{id}/domains/acme.com/verify`.

Une correspondance renseigne `VerifiedAt` et écrit `organization.domain_verified`. Un échec est un `409 verification_failed`, jamais un `200` avec `verified: false`, et sa description indique le nom et la valeur de l'enregistrement à publier ainsi que ce qui a été trouvé. Vérifier un domaine déjà vérifié le renvoie tel quel, sauf s'il est caduc : l'enregistrement est alors interrogé de nouveau, et une correspondance lève la caducité et écrit `organization.domain_recovered`. Un domaine appartient à une seule organisation au plus, vérifié ou non (`domain_taken`). Retirer un domaine arrête les futures adhésions automatiques et n'exclut personne.

La lecture du DNS passe par `ITxtResolver` (`Authagonal.Core.Services`) : `ResolveTxtAsync(name, ct)` renvoie les valeurs TXT publiées à un nom, une liste vide si les serveurs du nom répondent qu'il n'y en a aucune, et lève une exception lorsque la requête échoue (signalé comme `verification_failed` ; le texte de l'exception n'est jamais renvoyé). L'implémentation par défaut lit le DNS réel via DnsClient et réunit les chaînes de caractères d'un enregistrement en une seule valeur. Elle est enregistrée avec `TryAdd` : un résolveur que vous enregistrez avant `AddAuthagonal()` (un résolveur interne, DNS sur HTTPS) l'emporte. Un résolveur que vous écrivez ne doit pas avoir de cache : chaque appel doit interroger le DNS, sinon un enregistrement supprimé depuis continue d'être trouvé.

### Revérification d'un domaine vérifié {#re-checking-a-verified-domain}

Un domaine peut changer de mains : la preuve n'est donc pas acquise pour toujours. Environ une fois par jour, le serveur interroge de nouveau l'enregistrement de chaque domaine vérifié. Un domaine est sain tant qu'il n'est ni manqué ni caduc. Les domaines sains d'une organisation qui ne portent pas de `lastConfirmedAt` propre (voir plus bas) sont interrogés ensemble : quand l'un d'eux est à revérifier, tous le sont dans la même exécution. Un domaine sain qui en porte un est à revérifier d'après cette date, et n'en entraîne aucun autre. Un domaine absent ou caduc est à revérifier d'après sa propre dernière absence. Une interrogation se termine de l'une de ces trois façons :

- **Trouvé** : l'enregistrement est là et porte le jeton de la revendication. Rien n'est écrit sur un domaine sain sans date propre : une fois les interrogations de l'organisation terminées, une seule écriture met son `DomainsCheckedAt` à l'heure à laquelle elles ont commencé ; une journée de vérifications saines représente donc une écriture pour l'organisation, quel que soit le nombre de ses domaines. Un domaine sain dont la vérification n'a pas abouti (une interrogation en échec qui n'a pas été comptée, ou un stockage en échec) ne retient pas cette écriture : elle lui donne un `LastConfirmedAt` propre, la date qu'il affichait auparavant, et il est interrogé de nouveau seul lorsqu'il est à revérifier d'après cette date, en règle générale à l'exécution suivante. Quand la ligne de l'organisation n'a pas de place pour ces dates, `DomainsCheckedAt` est écrit sans elles, et un tel domaine apparaît alors comme confirmé à l'heure de l'exécution. Quand plus de dix vérifications d'une organisation n'ont pas abouti, c'est le résolveur ou le stockage qui est en échec : rien n'est écrit, et l'exécution suivante les interroge tous de nouveau. Rien n'est écrit non plus quand aucun enregistrement n'a été trouvé, à une exception près : quand toutes les vérifications ont abouti et qu'un échec n'a pas trouvé de place sur la ligne de l'organisation, `DomainsCheckedAt` est tout de même écrit, pour que ceux de ces domaines qui n'ont pas de `lastConfirmedAt` à eux ne soient pas interrogés de nouveau à chaque balayage. Quand chaque domaine sain porte une date propre, cette écriture n'a pas lieu. Un domaine qui avait été manqué ou était devenu caduc voit ses absences effacées et reçoit un `LastConfirmedAt`, qui disparaît à la prochaine écriture de `DomainsCheckedAt` dont l'exécution trouve son enregistrement. Une exécution qui n'interroge que des domaines ayant une date propre, dans une organisation qui a aussi des domaines sains sans date, laisse `DomainsCheckedAt` tel quel et date ceux qu'elle a trouvés.
- **Absent** : le DNS répond que le nom n'existe pas, qu'il n'a aucun enregistrement TXT, ou qu'aucun de ses enregistrements ne contient le jeton. Une interrogation en échec peut aussi compter comme une absence (voir ci-dessous). La première absence renseigne `FirstMissedAt` et conserve aussi sur la revendication, dans `LastConfirmedAt`, la dernière fois que l'enregistrement a été trouvé (si la ligne de l'organisation a la place pour cela) ; `MissedChecks` compte les absences. Le domaine devient **caduc** (`LapsedAt`) lorsque l'enregistrement a manqué pendant tout le délai de grâce, 7 jours par défaut, et qu'au moins trois vérifications ne l'ont pas trouvé. Le délai de grâce se mesure de `FirstMissedAt` à une vérification ultérieure qui ne trouve pas non plus l'enregistrement, et seulement entre des vérifications dont l'écart ne dépasse pas le délai de grâce, ou le double de `IntervalHours` s'il est plus long : si le dernier échec est plus ancien, `FirstMissedAt` et `MissedChecks` recommencent. Ainsi, quand les vérifications d'un domaine sont plus espacées que les deux, parce qu'une exécution en traite trop peu pour le nombre de domaines, rien ne devient caduc : augmentez `Organizations:DomainRecheck:MaxLookupsPerRun` ou le délai de grâce. Avec le balayage par défaut et assez d'interrogations par exécution, un domaine dont l'enregistrement reste absent devient caduc dans le délai de grâce plus environ deux intervalles, et un balayage par vérification, après la première absence ; trois vérifications doivent ne pas le trouver, si court que soit le délai de grâce. Avec `GraceDays` `0`, trois échecs rendent le domaine caduc quel que soit leur espacement.
- **Échec** : délai dépassé, `SERVFAIL`, `REFUSED`, aucun résolveur, un renvoi (referral) ou tout ce qui ne dit rien du nom. Le serveur interroge alors un nom témoin, `Organizations:DomainRecheck:ControlName` (`example.com` par défaut), qu'aucun demandeur ne contrôle. Si le nom témoin obtient une réponse, le DNS du serveur fonctionne et seul le nom de ce domaine est en échec : la vérification compte comme une absence, avec le même délai de grâce et les mêmes lignes d'audit. Si l'interrogation témoin échoue aussi, rien ne change et le domaine reste à vérifier : une exécution ultérieure le vérifie de nouveau. Il n'y a aucune limite de durée : tant que le nom témoin ne peut pas obtenir de réponse, une interrogation en échec n'est jamais comptée et aucun domaine ne devient caduc par elle, quelle que soit la durée, et chaque exécution journalise un avertissement pour chacun de ces domaines. Ainsi, un serveur qui ne peut pas faire de requêtes DNS ne rend jamais un domaine caduc, et le détenteur d'un domaine ne peut pas maintenir en vie une ancienne preuve en faisant échouer l'interrogation. Ce dernier point ne vaut que si le résolveur cesse à un moment de servir un enregistrement expiré : un résolveur configuré pour servir des enregistrements expirés sans limite continue de répondre avec l'ancien enregistrement quand l'interrogation échoue, et l'enregistrement est alors trouvé.

Avec un domaine caduc, personne ne rejoint plus automatiquement l'organisation du seul fait de son adresse, et l'annuaire de l'organisation n'ajoute personne de nouveau dont le `userName` est dans ce domaine ou dans l'un de ses sous-domaines (un sous-domaine vérifié pour lui-même est jugé selon sa propre revendication). Un `POST` n'applique pas cette règle à l'adresse de `emails` : un compte qu'il crée avec une adresse d'un domaine caduc, ou extérieure aux domaines vérifiés de l'organisation, a cette adresse non confirmée, sauf si une application de provisionnement répond `emailVerified`. Un `PUT` ou un `PATCH` avec `active: true`, pour quelqu'un qui n'est pas déjà un membre actif ou suspendu, l'applique en revanche aussi à l'adresse actuelle du compte (voir [SCIM](scim#organization-scoped-scim)). Les connexions OIDC et SAML propres à l'organisation continuent d'ajouter des membres comme auparavant, que les règles de connexion les rattachent à un locataire ou à un domaine hébergé, ou non. L'organisation garde ce qu'elle a : elle détient toujours le domaine, aucune autre organisation ne peut donc le revendiquer, `VerifiedAt` est conservé, et la caducité à elle seule ne retire rien aux membres existants : leurs sessions et leurs appartenances demeurent (les deux paragraphes suivants disent ce qu'un changement d'adresse ou une connexion ultérieurs peuvent encore rencontrer). Publier de nouveau l'enregistrement lève la caducité à la vérification suivante, ou immédiatement avec `POST /api/v1/organizations/{id}/domains/{domain}/verify`. Le jeton SCIM de l'organisation refuse d'ajouter, par un `POST` ou par `active: true`, un utilisateur dont le `userName` est dans le domaine et qui n'est pas déjà un membre actif ou suspendu, ne fait pas entrer un compte venu d'ailleurs par une adresse de ce domaine et ne confirme pas une telle adresse. Un membre que l'annuaire n'a pas encore désigné lui est rattaché. Les [règles de connexion](#sign-in-rules) du domaine s'appliquent toujours.

Un annuaire qui fait passer un membre à une autre adresse du domaine caduc (une nouvelle adresse e-mail, ou un nouveau `userName` lorsque l'ancien était l'adresse e-mail) laisse cette adresse non confirmée, car rien ne s'en porte garant, même si l'ancienne était confirmée. Comme après tout [changement d'adresse](scim#a-change-of-address) fait par un annuaire, rien de ce que le compte avait ne l'ouvre tant que la nouvelle adresse n'est pas prouvée : la connexion par mot de passe répond `403 address_changed`. Une authentification d'entreprise que le compte possède déjà peut la prouver, et l'adresse reste non confirmée. Lorsque le serveur exige une adresse confirmée pour se connecter, ce qu'il fait par défaut, la connexion par mot de passe répond alors `403 email_not_confirmed` tant que l'adresse n'est pas confirmée, ce que fait un lien de réinitialisation de mot de passe qui lui est envoyé. Une première connexion par une authentification que le compte n'avait pas le traite comme un compte qui n'a jamais confirmé son adresse : ses moyens de connexion [repartent de zéro](self-service-sso#adopting-an-account-that-never-confirmed-its-email).

La connexion SSO propre à l'organisation n'adopte plus, au titre d'un domaine caduc, [un compte qui appartient à une autre organisation](self-service-sso#an-account-that-belongs-to-another-organization). Un membre de deux organisations dont le subject OIDC ou le NameID SAML change est donc refusé par la connexion de cette organisation tant que le domaine est caduc, et admis tant qu'il est vérifié. Cela touche aussi les membres de l'organisation elle-même : un membre actif qui appartient également à une autre organisation et qui ne s'est pas encore connecté par la connexion est refusé avec `access_denied`. Lorsqu'une [règle de connexion](#sign-in-rules) du domaine n'autorise que cette connexion, la connexion par mot de passe et la réinitialisation du mot de passe sont refusées aussi : il ne peut donc pas se connecter tant que l'enregistrement n'est pas retrouvé, ou qu'un administrateur n'a pas lié le compte ([`POST /api/v1/profile/{userId}/identities`](admin-api)). Un tel membre dont l'annuaire a changé l'adresse est refusé aussi avec une authentification que le compte possède déjà, tant que l'adresse n'est pas [prouvée](scim#a-change-of-address) d'une autre manière. Un `PUT` ou `PATCH` de son annuaire qui active quelqu'un dont la création n'a jamais abouti est refusé comme une création, avec `400 invalidValue`.

**Limite connue.** Dans les magasins DynamoDB et Azure Table, une organisation est un seul élément dont la taille est limitée. Celle qui est stockée si près de la limite que même la plus petite forme d'une absence n'y tient pas (voir plus bas) n'enregistre aucune absence et ne devient pas caduque : chaque exécution qui interroge un tel domaine journalise un avertissement indiquant qu'il n'y a pas de place. Réduisez l'organisation, et une exécution ultérieure l'enregistrera.

Le jeton est public tant que l'enregistrement est publié : c'est une limite de toute preuve par DNS. Un détenteur ultérieur du domaine qui l'a noté peut le publier de nouveau : l'enregistrement est alors trouvé, ce qui lève aussi une caducité. Retirer le domaine de l'organisation met fin à la revendication pour de bon, car le revendiquer de nouveau crée un nouveau jeton. Un résolveur récursif peut aussi continuer à répondre depuis son cache jusqu'à l'expiration du TTL de l'enregistrement : un enregistrement supprimé peut donc encore être trouvé pendant ce temps. Un résolveur configuré pour servir des enregistrements expirés répond lui aussi au-delà du TTL et, sans limite à cela, un ancien enregistrement peut être trouvé indéfiniment : le résolveur utilisé par le serveur doit en fixer une.

La première absence et la caducité sont chacune journalisées en avertissement et auditées (`organization.domain_missed`, `organization.domain_lapsed`), et `organization.domain_recovered` est écrit lorsque l'enregistrement est retrouvé. L'API d'administration renvoie pour le domaine `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks` et `lapsedAt`, ainsi que `domainsCheckedAt` de l'organisation. `lastConfirmedAt` est la dernière fois que l'enregistrement a été trouvé. Une date que la revendication porte elle-même le dit, quoi que dise `domainsCheckedAt` ; un domaine sain qui n'en porte aucune affiche le `domainsCheckedAt` de l'organisation ou, s'il est plus récent, son `verifiedAt`. Une revendication qu'un administrateur a créée avec `"verified": true` n'a pas de jeton de vérification, n'est jamais interrogée et affiche `null`. `verified` reste `true` sur un domaine caduc. Chaque vérification qui n'a pas pu aboutir est journalisée en avertissement, avec l'organisation du domaine et la date de sa dernière confirmation. Un enregistrement trouvé ne prend pas de place dans la ligne de l'organisation, mais noter une absence en prend. Une absence ou une caducité qui ne tient pas est tentée une nouvelle fois sous sa forme la plus petite : une absence sans `lastConfirmedAt`, et une caducité réduite à `lapsedAt` et `lastMissedAt`, sans `firstMissedAt`, `missedChecks` ni `lastConfirmedAt`. Cette caducité prend moins de place que l'absence notée auparavant : un domaine dont l'absence a été notée a donc la place de devenir caduc. Quand même la plus petite forme d'une absence ne tient pas, elle n'est pas notée et le domaine ne devient pas caduc tant qu'il n'y a pas de place. Son `lastConfirmedAt` reste à sa propre date quand la revendication en porte une ; quand elle n'en porte pas, il continue de se lire comme confirmé au `domainsCheckedAt` de l'organisation, bien que son enregistrement n'ait pas été trouvé. Chaque exécution signale par leur nom, dans des avertissements, jusqu'à dix domaines d'une organisation dont elle n'a pas pu noter l'absence, puis indique combien il y en a encore. Quand il n'y a même pas de place pour `DomainsCheckedAt`, un avertissement le dit et les domaines sont interrogés de nouveau à chaque exécution. Retirez les domaines qui ne sont plus nécessaires. Une modification par un administrateur enregistre l'organisation telle qu'il l'a lue : faite pendant qu'une vérification ou un `verify` était noté, elle peut annuler ce qui venait de l'être. La vérification suivante note de nouveau le résultat d'une vérification. Un premier `verify` qu'une modification a annulé laisse la revendication non vérifiée, et aucune vérification n'examine une revendication non vérifiée : appelez de nouveau `verify`.

Seule une revendication qui a à la fois `VerifiedAt` et `VerificationToken` est revérifiée. Un hôte qui a renseigné `VerifiedAt` lui-même sur une revendication munie d'un jeton voit celle-ci revérifiée comme les autres : videz le jeton, ou désactivez la revérification. Dans les magasins SQL, DynamoDB et Azure Table, une ligne d'organisation illisible est ignorée et journalisée, et ses domaines ne sont plus revérifiés tant qu'elle n'est pas réparée.

**Après la mise à niveau.** La revérification est activée par défaut. Une revendication vérifiée par une version antérieure est réputée confirmée pour la dernière fois à son `VerifiedAt` ; elle est donc interrogée peu après le premier démarrage. Si son enregistrement TXT a été supprimé depuis, le domaine cesse d'admettre automatiquement de nouveaux membres environ une semaine plus tard. Pour le rétablir, publiez de nouveau l'enregistrement (l'API d'administration donne `recordName` et `recordValue` du domaine). Pour désactiver la revérification, mettez `Organizations:DomainRecheck:Enabled` à `false` ; un domaine déjà caduc le reste jusqu'à ce qu'il soit vérifié de nouveau. Les autres réglages sont dans [Configuration](configuration#verified-domain-re-check).

**Qui l'exécute.** `AddAuthagonal` exécute la revérification en tant que service hébergé sur le leader du cluster. Un hôte construit sur `AddAuthagonalCore`, par exemple multi-locataire, n'obtient pas ce service : appelez `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` sur un seul nœud, dans la portée de chaque locataire, en repassant le `NextCursor` de ce locataire à l'appel suivant.

Si le résolveur du serveur répond qu'un nom n'existe pas alors qu'il ne le sert simplement pas (DNS à vue partagée ou filtrant), cela compte comme une absence : enregistrez votre propre `ITxtResolver`, ou désactivez la revérification. Le nom témoin doit être un nom dont l'interrogation échoue chaque fois que le serveur ne peut pas atteindre le DNS où se trouvent les domaines revendiqués. Ne modifiez `Organizations:DomainRecheck:ControlName` que si le résolveur du serveur répond pour les domaines revendiqués et pas pour `example.com`. Un nom que seul un résolveur interne sert obtiendrait une réponse alors que tous les domaines publics échouent, et ces domaines deviendraient caducs.

Pendant une mise à niveau progressive, un ancien nœud qui enregistre une organisation perd les nouveaux champs. Le délai de grâce recommence alors, et un domaine caduc admet des membres jusqu'à redevenir caduc. Les anciens nœuds ignorent la caducité.

**Vérifié sans preuve DNS.** Un hôte qui détient déjà sa propre preuve d'un domaine, ou qui importe des domaines vérifiés depuis un autre système, saute l'enregistrement TXT : `POST /api/v1/organizations/{id}/domains` avec `{ "domain": "acme.com", "verified": true }` enregistre aussitôt la revendication comme vérifiée, qu'elle soit nouvelle ou une revendication non vérifiée déjà présente, et renseigne `VerifiedAt`. Le domaine d'une autre organisation reste en `409 domain_taken`, et sans l'indicateur une revendication reste non vérifiée. La ligne d'audit est `organization.domain_added` (nouvelle revendication) ou `organization.domain_verified` (revendication existante) ; son détail se termine par `proof=none`. La revendication ne conserve aucun jeton de vérification : il n'y a aucun enregistrement à publier et la revérification la laisse telle quelle. Une revendication déjà vérifiée conserve son jeton et reste revérifiée, et `"verified": true` ne lève pas une caducité. Pour une revendication sans jeton, `recordValue` est une chaîne vide ; `verify` sur une telle revendication non vérifiée ou caduque lui attribue d'abord un jeton, et répond `409 verification_failed` avec l'enregistrement à publier.

### Ce que signifie un domaine vérifié pour l'authentification unique {#what-a-verified-domain-means-for-single-sign-on}

Un domaine vérifié est détenu par son organisation. Une connexion SSO qui appartient à une **autre** organisation
ne peut ni adopter un compte sur ce domaine ni en créer un. Une connexion au niveau du locataire dont les
`AllowedDomains` mentionnent le domaine adopte un compte existant et crée un compte confirmé. Une connexion au niveau
du locataire sans `AllowedDomains` n'y adopte aucun compte, et crée un utilisateur inconnu avec un e-mail non
confirmé. Un compte déjà lié à un sujet amont n'est pas réévalué, sauf si un [changement d'adresse](scim#a-change-of-address) fait par un annuaire n'est pas prouvé. La règle complète figure dans
[Domaines qu'une organisation a vérifiés](self-service-sso#domains-an-organization-has-verified).

Un domaine qu'aucune organisation n'a vérifié n'est pas protégé : le revendiquer sans le vérifier ne change rien
aux connexions qui peuvent parler en son nom. La connexion propre d'une organisation n'y adopte pas pour autant
[un compte qui appartient à une autre organisation](self-service-sso#an-account-that-belongs-to-another-organization).

## Rattrapage (backfill) {#backfill}

Avant les organisations, `AuthUser.OrganizationId` était un texte libre. `POST /api/v1/organizations/backfill` regroupe les utilisateurs selon cette chaîne exacte et crée une organisation par valeur distincte, avec une appartenance `active` (sans rôle) pour chaque utilisateur. Le slug est la valeur en minuscules, chaque suite d'autres caractères étant réduite à un tiret (`-2`, `-3`, etc. en cas de collision), le nom d'affichage est la valeur elle-même, et l'organisation est marquée de la clé de métadonnées `legacyOrganizationId`. Le corps est `{ "dryRun": true }` ; **une simulation est la valeur par défaut**, y compris sans corps, et n'écrit rien.

Le relancer est idempotent : une organisation déjà marquée pour une valeur est réutilisée, même après un renommage, et un utilisateur qui a déjà une appartenance est compté dans `usersSkipped`. La réponse contient `dryRun`, `organizationsCreated`, `membershipsCreated`, `usersSkipped`, `organizations` (les 50 premières, chacune avec `legacyValue`, `slug` et `users`) et `truncated`. Une exécution examine au plus 50 000 utilisateurs ; `truncated: true` signifie qu'il faut la relancer. Une exécution réelle écrit `organization.backfill`.

## Inviter des personnes {#inviting-people}

`POST /api/v1/profile/invite` accepte `email` (obligatoire), `firstName`, `lastName`, `locale`, `organizationId` et `organizationRoles`. Il crée aussitôt le compte, non confirmé et sans mot de passe utilisable, et envoie un lien par e-mail ; la réponse est `200` avec `{ "userId", "email" }`. Avec `organizationId`, il écrit aussi une appartenance `invited` avec les rôles, `InvitedByUserId` (l'administrateur appelant) et `InvitedAt`, et l'e-mail nomme l'organisation et reprend sa marque ([Personnalisation de la marque](branding#organisation-branding-in-invitation-emails)). Tout ce qui concerne l'organisation est vérifié avant la création du compte, de sorte qu'une invitation refusée ne laisse pas d'utilisateur orphelin. Seuls de nouveaux comptes peuvent être invités : une adresse existante donne `409 user_already_exists`, et un utilisateur existant est ajouté par `POST /api/v1/organizations/{id}/members`.

Le lien porte un grant `password_reset` à usage unique, d'une durée de sept jours, que le `POST /api/auth/reset-password` existant échange ; il n'y a pas de second point de terminaison d'échange. Définir le mot de passe confirme l'adresse et déclenche `IAuthHook.OnEmailConfirmedAsync`, et le hook d'activation de la bibliothèque fait passer en `active` chaque appartenance `invited` de l'utilisateur (en conservant les rôles, l'auteur de l'invitation et son horodatage, et en renseignant `JoinedAt`) et écrit `organization.member.joined`, avec le nouveau membre comme acteur. Une ligne `suspended` ou `active` n'est pas touchée, un échec du magasin est journalisé et ne fait jamais échouer la confirmation, et le hook est idempotent. Il s'exécute partout où la bibliothèque déclenche `OnEmailConfirmedAsync`, quels que soient les hooks que votre hôte enregistre.

`POST /api/v1/profile/{userId}/resend-invite` génère un nouveau lien et l'envoie : `404 user_not_found`, `400 already_accepted` une fois l'adresse confirmée (utilisez plutôt une réinitialisation de mot de passe, dont l'e-mail n'est envoyé qu'à un compte qui a un mot de passe) et `502 invite_email_failed` lorsque l'envoi lève une exception. Un compte dont [un annuaire a changé l'adresse](scim#a-change-of-address) ne compte ni comme confirmé ni comme accepté tant que la nouvelle adresse n'est pas prouvée : le lien est envoyé et ce que le compte avait est d'abord retiré. Lorsqu'aucun mot de passe ne permet de se connecter à la nouvelle adresse parce que son domaine est routé vers une connexion, la réponse est à la place `409 address_confirmation_required` et rien n'est retiré : [confirmez l'adresse](scim#what-an-administrator-can-do). Tout compte qui n'est pas encore confirmé reçoit la même réponse lorsqu'une [règle de connexion](#sign-in-rules) sur le domaine de son adresse exclut le mot de passe, puisque le lien définit un mot de passe et que cela y est refusé : rien n'est retiré et rien n'est envoyé. La première invitation est plus indulgente : un envoi en échec est journalisé, et l'utilisateur et le lien existent, car l'invitation peut être renvoyée. Une invitation renvoyée nomme l'organisation lorsque l'utilisateur a exactement une appartenance `invited`. **À vérifier avant de renvoyer à une adresse jamais confirmée :** sauf si une acceptation est enregistrée sur le compte pour son adresse actuelle, un nouvel envoi retire d'abord son mot de passe, ses connexions externes, ses seconds facteurs, ses sessions et ses grants, hormis les liens de mot de passe et d'invitation déjà envoyés, et la personne les reconfigure par le nouveau lien. Une acceptation est enregistrée pour une seule adresse, sous la forme d'une empreinte de celle-ci, et ne compte que tant que le compte a cette adresse : un compte déplacé vers une autre adresse doit accepter de nouveau, et un compte revenu à l'ancienne n'est de nouveau reconnu que si rien n'a été enregistré entre-temps pour une autre adresse, un compte ne portant qu'un seul enregistrement de ce type. Elle est enregistrée lorsqu'un lien de confirmation ou de mot de passe envoyé par e-mail est suivi (accepter une invitation en suit un), lorsqu'un administrateur confirme l'adresse (`POST /api/v1/profile/confirm-email`, ou `emailConfirmed: true` sur `PUT /api/v1/profile`), lors d'une connexion par une connexion de confiance pour l'adresse qu'a le compte (lorsque la connexion affirme cette adresse, que le fournisseur ne dit pas `email_verified: false` et que le domaine n'est pas routé vers une autre connexion), et lorsqu'une adresse confirmée perd ce statut : par `emailConfirmed: false`, un renommage par un annuaire, ou un import ou une migration. Ajouter quelqu'un à une organisation, ou rendre une appartenance active, ne dit rien de l'adresse et n'enregistre rien. Un renvoi qui constate que, pendant son exécution, un tel enregistrement a été fait ou que l'adresse a été confirmée répond `already_accepted` et n'envoie rien. Une personne qui accepte après la dernière écriture du renvoi sur le compte garde ce avec quoi elle a accepté, et l'e-mail part quand même. Une suppression déjà commencée est menée à son terme : un mot de passe défini en suivant un lien envoyé par e-mail est conservé, tandis qu'une connexion qui enregistre son acceptation après l'effacement du mot de passe et avant le retrait des connexions externes ne garde ni l'un ni les autres, et renvoyer l'invitation envoie alors un lien sans rien supprimer. Aucune version antérieure n'écrivait cet enregistrement : un compte d'une version antérieure encore non confirmé n'en a donc aucun, un nouvel envoi le fait repartir de zéro et la personne accepte de nouveau depuis l'e-mail. Cela comprend une personne invitée sous v0.32.0 qui a accepté uniquement en se connectant par la connexion OIDC ou SAML de son organisation, sans jamais suivre le lien envoyé, sauf si une connexion postérieure à la mise à niveau a enregistré son adresse comme décrit plus haut (se connecter n'enregistre rien lorsque la connexion n'est pas de confiance pour elle ou que le fournisseur affirme une autre adresse) ; un compte qui a accepté par le lien et dont un administrateur a ensuite marqué l'adresse comme non confirmée ; et un compte importé ou créé par un administrateur et jamais confirmé, même utilisé chaque jour. Pour qu'un tel compte garde ce qu'il a, ne renvoyez pas d'abord : faites marquer l'adresse comme confirmée par un administrateur avec `emailConfirmed: true` sur `PUT /api/v1/profile`. Lorsqu'un annuaire a changé l'adresse, la même requête doit aussi envoyer la nouvelle adresse dans `email`. Un renvoi répond alors `already_accepted` et ne supprime rien. Si le compte a un mot de passe et qu'aucune [règle de connexion](#sign-in-rules) du domaine de l'adresse ne l'interdit, la personne peut à la place le réinitialiser, le lien enregistrant l'acceptation (sur un compte dont l'adresse changée n'est pas prouvée, une réinitialisation retire ce que le compte a) ; sinon, rien n'est envoyé. Un lien d'invitation déjà envoyé reste utilisable tant que le compte a l'adresse à laquelle il a été envoyé.

L'e-mail passe par `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)`, un membre d'interface avec implémentation par défaut dont le corps envoie l'e-mail de réinitialisation de mot de passe avec le lien d'acceptation, de sorte qu'un hôte doté de son propre `IEmailService` continue de livrer un lien fonctionnel ; redéfinissez-le pour envoyer votre propre invitation. L'expéditeur intégré rédige l'invitation dans la langue de l'administrateur qui invite lorsque la bibliothèque la fournit (le premier `Accept-Language` reconnu, sinon le `locale` de la requête), sinon dans celle de la personne invitée, et à défaut en anglais.

`IInviteLinkBuilder` (`Authagonal.Core.Services`) décide où pointe le lien : `Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`. L'implémentation par défaut renvoie `{issuer}/accept-invite?p=<token>`, avec `&organization=<slug>` pour une invitation dans une organisation, les deux échappés. Enregistrez la vôtre avant `AddAuthagonal()` (ajoutée avec `TryAdd`) pour servir la page ailleurs, par exemple sur le domaine propre d'une organisation ; l'invitation et le renvoi construisent tous leurs liens par ce biais.

## La page d'acceptation d'invitation {#the-accept-invite-page}

L'application de connexion sert `/accept-invite` à la racine de l'hôte, en dehors du chemin de base `/login`, et le repli SPA du serveur autonome la sert. Elle lit le jeton dans `p`, demande un nouveau mot de passe deux fois, le valide selon la politique de mot de passe et l'envoie à `/api/auth/reset-password`. Lorsque le lien porte `organization`, la page nomme cette organisation : par son nom d'affichage si les données de démarrage de l'hôte (`getOrganization()`) contiennent la même organisation, sinon par le slug du lien, ce qu'affiche le serveur autonome. Un lien sans jeton affiche un message « invalide ou expiré » et aucun formulaire ; un jeton inconnu ou expiré affiche le même message lors de l'envoi du mot de passe. Un mot de passe que le serveur refuse (`weak_password`) affiche le message du serveur. Les textes existent dans les onze langues. Un hôte basé sur le paquet npm importe `AcceptInvite` depuis `@authagonal/login` et le monte sur `/accept-invite`.

## Appeler les services depuis le code {#calling-the-services-from-code}

Les points de terminaison sont minces : `OrganizationOperations` et `UserInviteOperations` (`Authagonal.Server.Services`, enregistrés avec une portée et `TryAdd`) portent chaque règle, chaque code d'erreur et chaque ligne d'audit, de sorte qu'une surface propre à l'hôte (une route de portail, un outil) peut les appeler et écrire les mêmes lignes. `OrganizationOperations` offre `ListPageAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`, `ListMembersPageAsync`, `AddMemberAsync`, `UpdateMemberAsync`, `RemoveMemberAsync`, `AddDomainAsync`, `VerifyDomainAsync`, `RemoveDomainAsync`, `ListUserOrganizationsAsync` et `BackfillAsync` ; `UserInviteOperations` offre `InviteAsync` et `ResendInviteAsync`. `OrganizationScimOperations` offre `GetSettingsAsync`, `SetSettingsAsync` et `ClearSettingsAsync`. Elles reçoivent l'acteur d'audit sous forme de chaîne et n'utilisent aucun type HTTP ; qui peut les appeler (qui peut inviter dans une organisation, à quelle fréquence une invitation peut être renvoyée) relève de la politique de l'hôte.

Chacune renvoie un `OperationResult<T>` : `Outcome` (`Ok`, `Invalid`, `NotFound`, `Conflict` ou `Failed`), `Value`, `Error` (le code), `Message`, `Fields` et `Succeeded`. L'API d'administration fait correspondre les résultats à `400`, `404`, `409` et `502`. Une liste renvoie un `ResultPage<T>` (`Items` et `NextCursor`). `ListUserOrganizationsAsync` et `BackfillAsync` renvoient directement leur valeur.

## Règles de connexion {#sign-in-rules}

Une organisation peut fixer par quelles méthodes de connexion ses membres peuvent entrer. La règle est `Organization.SignInRules` ; elle se définit par HTTP ([API d'administration](admin-api#sign-in-rules)) et se stocke avec l'organisation dans chaque magasin. Nul signifie aucune règle : toute méthode que l'hôte propose est permise, comme avant l'existence de la propriété, et une ligne écrite auparavant se lit comme nulle. Un hôte qui ne définit aucune règle et ne donne aucun `registrationDomains` ne voit aucune réponse changer.

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` énumère ce qui est permis : `password`, `passkey` ou l'identifiant d'une connexion OIDC ou SAML, au niveau du locataire ou propre à l'organisation. Les connexions Microsoft, Google et Apple de l'hôte sont des connexions OIDC ; elles se nomment donc avec les identifiants que l'hôte leur a donnés (`entra` et `google` ci-dessus ne sont que des exemples). Au moins une est requise.
- `tenantPins` associe à une connexion OIDC de `methods` les identifiants de locataire Entra qu'elle admet : une connexion par ce biais ne réussit que si le `tid` de l'id_token en fait partie (sans tenir compte de la casse). Les locataires sont indiqués dans la règle et jamais recherchés.
- `hostedDomainPins` énumère les connexions OIDC de `methods` qui n'admettent qu'un id_token dont le `hd` est l'un des domaines vérifiés de l'organisation. Un compte Google personnel ne porte pas de `hd` et est refusé.

Un pin lit une assertion de l'id_token ; seule une connexion OIDC peut donc en porter un : un pin sur une connexion SAML donne `400 invalid_pin`. Déplacer une connexion vers une autre organisation la retire de fait de la règle de la première, et les connexions par son intermédiaire sont refusées pour les adresses de cette organisation : mettez donc d'abord une nouvelle règle en place.

### Quelle règle s'applique à une adresse {#which-rule-holds-an-address}

Une adresse relève de la règle de l'organisation dont le domaine **vérifié** correspond le plus longuement au domaine de l'adresse, en remontant les libellés de droite à gauche : `p@eng.acme.com` relève d'un `eng.acme.com` vérifié avant un `acme.com` vérifié. Seule une organisation qui a une règle participe, un domaine non vérifié ne couvre personne, et une règle s'applique que l'organisation soit activée ou non. Une adresse sans règle n'est soumise à aucune restriction.

Chaque processus garde un instantané des règles et des domaines vérifiés des organisations et le reconstruit quand il dépasse `Cache:SignInRulesCacheSeconds` (`30` par défaut, voir [Configuration](configuration)) ; entre deux reconstructions, une connexion ne lit pas le magasin des organisations. Une écriture de ce processus sur une organisation abandonne l'instantané aussitôt ; le changement d'une autre instance apparaît dans ce délai. Une reconstruction qui échoue fait échouer la connexion qui en avait besoin, au lieu de la juger sans règle.

### Ce que dit un refus {#what-a-refusal-says}

Une méthode que la règle n'autorise pas est refusée avec le code `sign_in_method_not_allowed` et une `error_description` qui nomme les méthodes permises par leur nom d'affichage : "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." (la réponse de l'API est en anglais). Les connexions viennent d'abord, puis la passkey, puis le mot de passe. Une connexion que la règle autorise mais dont le jeton ne vient pas du locataire ou du domaine hébergé épinglé (ou ne porte ni `tid` ni `hd`) est refusée avec `sign_in_account_not_managed` et "Your organization requires you to sign in with your organization's Acme Entra account.". Les réponses incluent `allowedMethods`, et l'application de connexion affiche sa propre traduction du code. Voir [API d'authentification](auth-api#sign-in-rule-refusals).

### Où une règle est appliquée {#where-a-rule-is-enforced}

| Voie d'entrée | Compte comme | Un refus est |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`, après le contrôle `sso_required` et avant celui du mot de passe, de sorte qu'un mauvais mot de passe reçoit la même réponse qu'un bon |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`, après le contrôle `sso_required` |
| Le rappel OIDC | la connexion, avec ses pins `tid` et `hd` | une redirection portant l'erreur, qui parvient à l'application de connexion sous la forme `?error=<code>` (à l'application cliente elle-même après `idp_hint`, ou lorsque la connexion a été dirigée vers la connexion d'une organisation), avant la création d'un utilisateur à la volée |
| L'ACS SAML | la connexion | la même redirection, avant la création d'un utilisateur |
| `POST /api/auth/register` | `password` | `409 sso_required` vers la connexion quand exactement une méthode externe est permise, sinon `403` |
| `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` | `password` | `403`, et aucun e-mail n'est envoyé |

La règle se trouve par l'adresse de l'utilisateur enregistré quand il existe, sinon par l'adresse que porte la connexion ; un refus ne laisse rien : ni utilisateur, ni session. La réinitialisation du mot de passe se contrôle à l'utilisation du jeton : un lien de réinitialisation ou une invitation envoyés avant la règle sont refusés après elle, le mot de passe reste inchangé et le jeton n'est pas consommé. L'acceptation d'une invitation passe par la réinitialisation du mot de passe ; la règle couvre donc aussi les invités.

Une règle vaut aussi pour un compte dont l'[adresse changée](scim#a-change-of-address) n'est pas prouvée. Lorsqu'elle exclut le mot de passe, aucun lien de réinitialisation n'est envoyé et une authentification d'entreprise ou par passkey refusée dit `address_changed_contact_admin` : une authentification d'entreprise prouve l'adresse, ou un administrateur la confirme.

### Une session est contrôlée de nouveau {#a-session-is-checked-again}

Une session se souvient de la façon dont elle a été ouverte : son cookie porte une assertion `sign_in_method` (`password`, `passkey`, un identifiant de connexion ou `urn:authagonal:admin-token` sur un jeton émis par un administrateur ; une connexion dont l'identifiant est `password` ou `passkey` porte à la place `urn:authagonal:connection:password` ou `...:passkey`, qu'aucune liste de règle ne nomme ; une règle la refuse donc et elle n'est jamais comptée comme la méthode intégrée) qui n'arrive jamais dans un jeton. L'étape MFA qui termine une connexion conserve la méthode qu'elle termine ; une connexion par mot de passe achevée avec TOTP reste donc `password`. Un cookie antérieur à l'assertion compte comme la connexion de son `upstream_connection_id` s'il en a une, sinon comme `password`.

- **Sur `/connect/authorize`**, une session par cookie dont la méthode n'est plus permise par la règle, ou dont le `tid` ou `hd` fédéré ne passe plus un pin, est déconnectée et traitée comme non connectée : `login_required` avec `prompt=none`, sinon l'application de connexion, avec l'adresse de l'utilisateur comme `login_hint` quand la requête n'en donnait pas. Une session dont la méthode passe encore n'est pas touchée. Un hôte qui sert authorize depuis `Authagonal.Protocol` obtient la même réponse de `UserStoreOidcSubjectResolver.ResolveAsync`, qui refuse avec `OidcRejection.LoginRequired`.
- **Au refresh**, `ResolveRefreshAsync` refuse avec `OidcRejection.AccessDenied` ; cela refuse ce refresh (`400 invalid_grant`) sans révoquer l'autorisation, la session revient donc quand la règle autorise de nouveau la méthode de la session. La méthode voyage dans l'autorisation comme `OidcSubject.SignInMethod`, et le `tid` et le `hd` fédérés que lisent les pins voyagent à côté comme `OidcSubject.SignInTenantId` et `OidcSubject.SignInHostedDomain`, sans qu'aucun n'arrive jamais dans un jeton. Une autorisation d'appareil reprend ceux de la session qui l'approuve.
- **À l'approbation de l'appareil** (`POST /api/auth/device/approve`), la session par cookie qui approuve est contrôlée comme sur `/connect/authorize` : une session dont la méthode ou les pins ne passent plus est déconnectée et reçoit `401 not_authenticated`, comme un appelant sans session, et le code d'appareil reste non approuvé.
- **Un jeton émis par un administrateur** (`POST /api/v1/token`) est marqué `urn:authagonal:admin-token` et exempté : personne ne s'est connecté, il n'y a donc rien à contrôler.

Un échange de code n'est pas contrôlé de nouveau, car un code est émis par un authorize qui vient de contrôler.

### Domaines d'inscription {#registration-domains}

Une connexion OIDC ou SAML au niveau du locataire peut donner `registrationDomains`, les domaines de messagerie dont les titulaires sont dirigés vers elle à l'inscription. Une politique comme « tout le personnel de cette entreprise s'inscrit avec sa connexion Microsoft » devient ainsi de la configuration (`["acme.com", "acme.co.uk"]`). Elle ne s'applique qu'à l'inscription et après les règles de l'organisation : la règle d'une organisation décide d'abord, et une règle qui permet le mot de passe laisse l'adresse s'inscrire quoi que dise une connexion. Un domaine listé couvre ses sous-domaines, la correspondance la plus longue l'emporte et, à la différence de `allowedDomains`, il ne refuse jamais une connexion par mot de passe. La réponse est le propre `409 sso_required` de la connexion, avec une `redirectUrl` qui porte l'adresse comme `loginHint`. Une connexion propre à une organisation ne peut pas en porter (`400 invalid_request`).

### La consultation sign-in-methods {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` est anonyme et répond aux méthodes qu'une adresse peut utiliser, pour que l'application de connexion n'affiche que celles-là, avec un avis que l'organisation limite la façon dont ses membres se connectent. Elle ne lit que le domaine de l'adresse et ne dit jamais si un compte existe. Voir [API d'authentification](auth-api#sign-in-methods).

Les endpoints sont tout aussi minces ici : `OrganizationSignInRulesOperations` a `GetSignInRulesAsync`, `SetSignInRulesAsync` et `ClearSignInRulesAsync`, et `AddDomainAsync` accepte un `verified` facultatif. `SignInRuleService` est l'unique endroit que chaque voie d'entrée interroge : `FindAsync`, `EvaluateAsync` et `EvaluateRegistrationAsync` jugent, et `GetSignInMethodsAsync` répond à la consultation. Un hôte qui écrit des organisations par une autre voie appelle `Invalidate()` ou attend que l'instantané vieillisse.

## Actions d'audit {#audit-actions}

Chaque écriture passe par `IAuditLogger`, avec le type d'entité `organization` (`user` pour les deux dernières) et le sujet de l'administrateur appelant comme acteur (la [revérification](#re-checking-a-verified-domain) écrit sous `system:domain-recheck`).

| Action | Écrite lorsque | Détail |
|---|---|---|
| `organization.created` | une organisation est créée | le slug |
| `organization.updated` | une organisation est mise à jour | le slug |
| `organization.deleted` | une organisation est supprimée | le slug |
| `organization.member.added` | un membre est ajouté | `user=<userId>` |
| `organization.member.updated` | le statut ou les rôles d'un membre changent | `user=<userId>` |
| `organization.member.removed` | un membre est retiré | `user=<userId>` |
| `organization.member.invited` | une invitation crée l'appartenance `invited` | `user=<userId>` |
| `organization.member.joined` | une appartenance `invited` passe en `active` à la confirmation de l'e-mail (l'acteur est l'utilisateur) | `user=<userId>` |
| `organization.domain_added` | un domaine est revendiqué | `domain=<domain>` |
| `organization.domain_verified` | un domaine est prouvé | `domain=<domain>` |
| `organization.domain_missed` | l'enregistrement d'un domaine vérifié manque pour la première fois | `domain=<domain>` |
| `organization.domain_lapsed` | un domaine devient caduc et n'admet plus personne automatiquement | `domain=<domain>` |
| `organization.domain_recovered` | la revérification retrouve un enregistrement manquant, ou la vérification lève une caducité | `domain=<domain>` |
| `organization.domain_removed` | un domaine est libéré | `domain=<domain>` |
| `organization.sign_in_rules_set` | une règle de connexion est définie | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | une règle de connexion est supprimée | le slug |
| `organization.scim_settings_set` | les paramètres SCIM sont définis | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | les paramètres SCIM sont supprimés | le slug |
| `scim.organization_member_added` | un annuaire SCIM ajoute un membre | `<userId>` |
| `scim.organization_member_linked` | un annuaire SCIM relie un membre | `<userId>` |
| `organization.backfill` | un backfill qui n'est pas une simulation | `organizationsCreated=<n> membershipsCreated=<n>` |
| `user.invited` | quelqu'un est invité | l'adresse avec la partie locale masquée (`***@acme.com`) |
| `user.invite_resent` | une invitation est renvoyée | idem |

Les lignes ci-dessus passent par `AuditEntry` (`Authagonal.Core.Services`), qui porte l'organisation concernée par une ligne comme un champ à part entière : `OrganizationId`. Voir [Lignes d'audit par organisation](#audit-rows-by-organization). Les lignes `scim.` ont l'identifiant SCIM pour acteur, et le [SCIM limité à une organisation](scim#audit-and-events) en écrit d'autres.

### Lignes d'audit par organisation {#audit-rows-by-organization}

`IAuditLogger` a un membre d'interface par défaut, `LogAsync(AuditEntry entry, CancellationToken ct = default)`, qui transmet sans changement au `LogAsync(actor, action, entityType, entityId, detail, ct)` à six paramètres. `AuditEntry` est `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`. Chaque ligne que la bibliothèque écrit au sujet d'une organisation passe par ce nouveau membre avec `OrganizationId` renseigné : les actions `organization.*` ci-dessus (y compris `organization.member.invited` de l'invitation et `organization.member.joined` de l'activation), la ligne `scim.organization_member_added` et les autres lignes du [SCIM limité à une organisation](scim#audit-and-events), ainsi que les lignes des connexions SSO et des jetons SCIM (`saml_connection.created`, `saml_connection.updated`, `saml_connection.deleted`, `oidc_connection.created`, `oidc_connection.updated`, `oidc_connection.deleted`, `scim_token.created` et `scim_token.revoked`) d'une connexion ou d'un jeton liés à une organisation, dont `OrganizationId` est null lorsqu'ils ne le sont pas. Deux lignes n'en portent aucun : `organization.backfill`, qui couvre de nombreuses organisations, et `user.invited`, qui concerne l'utilisateur (la ligne propre à l'organisation est écrite dans le même appel). `user.invite_resent` porte l'id de l'organisation de l'invitation en attente, et aucun lorsqu'aucune organisation unique n'est en attente.

Un logger qui redéfinit ce membre peut stocker et lire les lignes par organisation ; un logger qui n'implémente que la méthode à six paramètres reçoit chaque ligne exactement comme avant, de sorte qu'un hôte qui ne change rien ne voit rien changer. La bibliothèque ne conserve aucune ligne d'audit elle-même ; les lire par organisation incombe donc au logger de l'hôte. Pour ce que la bibliothèque stocke elle-même, voir [Lire les événements d'une organisation](#reading-an-organizations-events).

## Événements d'organisation {#organization-events}

Un hôte qui doit tenir à jour quelque chose qui lui est propre (des sièges, la facturation, un cache de qui peut faire quoi) peut demander à la bibliothèque de le prévenir de chaque changement. Chaque changement apporté à une organisation, à l'une de ses appartenances ou à l'un de ses domaines est enregistré dans le stockage propre à l'hôte, puis remis à un récepteur (sink) que l'hôte enregistre, quelle que soit l'origine du changement : l'API d'administration, une invitation et son activation, l'appartenance automatique, une connexion propre à une organisation, SCIM, la purge d'un compte supprimé, ou un appel de l'hôte à `OrganizationOperations` ou aux stores. Une revérification qui ne fait que noter quand un domaine a été trouvé ou manquant pour la dernière fois ne déclenche aucun événement ; une caducité, et sa levée, sont des `organization.updated`.

**Les événements sont désactivés tant qu'un hôte ne les active pas.** Sans l'appel ci-dessous, rien n'est enregistré, décoré ni distribué, aucune table n'est créée, et les organisations se comportent comme toujours.

### Activer les événements {#turning-events-on}

Implémentez `IOrganizationEventSink` (`Authagonal.Core.Services`) et enregistrez-le avec `AddAuthagonalOrganizationEvents<TSink>` :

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

**L'ordre des appels compte.** Appelez-le après `AddAuthagonal` (ou `AddAuthagonalCore`) et après l'enregistrement du fournisseur de stockage. Il décore les `IOrganizationStore` et `IOrganizationMembershipStore` enregistrés à ce moment-là (le dernier enregistrement de chacun, quelle que soit sa durée de vie) ; un store enregistré après l'appel n'est donc pas capturé. Si l'un des deux stores n'est pas enregistré, il lève `InvalidOperationException` en nommant cet ordre, et il en lève une aussi s'il est appelé deux fois. Il enregistre le récepteur avec la portée « scoped » (une nouvelle portée par passe de distribution), les `OrganizationEventOptions` configurées en singleton (leur présence indique à la route des événements et aux autres composants que les événements sont activés), le distributeur comme service hébergé, et un `IOrganizationEventStore` en mémoire seulement lorsque le fournisseur de stockage n'en a enregistré aucun ; le store en mémoire perd ses événements avec le processus, utilisez donc un fournisseur qui les conserve (voir [Où les événements sont stockés](#where-events-are-stored)).

**Vos stores d'organisations doivent fonctionner en dehors d'une requête.** Les événements sont destinés à un hôte dont les stores d'organisations résolvent les mêmes données en dehors d'une requête. Le distributeur les résout dans une portée d'arrière-plan sans requête : des stores qui choisissent leur locataire d'après la requête en cours feraient résoudre les entrées pour le mauvais locataire, ou pour aucun.

`OrganizationEventOptions` a cinq paramètres, tous de type `TimeSpan` et tous strictement positifs, `RetryMaxDelay` ne pouvant pas être plus court que `RetryInitialDelay` :

| Paramètre | Valeur par défaut | Signification |
|---|---|---|
| `PendingTimeout` | 30 secondes | L'ancienneté que doit avoir une écriture annoncée mais jamais validée avant que le distributeur la résolve d'après l'état actuel du store |
| `PollInterval` | 2 secondes | La fréquence à laquelle le distributeur cherche du travail |
| `RetryInitialDelay` | 1 seconde | L'attente avant qu'un événement sur lequel le récepteur a levé une exception soit proposé de nouveau ; chaque nouvel échec du même événement la double |
| `RetryMaxDelay` | 5 minutes | L'attente maximale entre deux tentatives sur un événement |
| `Retention` | 30 jours | La durée pendant laquelle un événement remis est conservé, comptée depuis son `OccurredAt`, avant d'être purgé ; au moins 1 heure |

`PollInterval` ne peut pas dépasser 1 jour, et les quatre autres 36500 jours ; l'enregistrement refuse une valeur plus longue, ainsi qu'une `Retention` inférieure à 1 heure.

### L'événement {#the-event}

`OrganizationEvent` (`Authagonal.Core.Models`) porte :

| Propriété | Signification |
|---|---|
| `Id` | Unique, et identique à chaque nouvelle remise du même événement |
| `Type` | L'un des dix types ci-dessous (les constantes de `OrganizationEventTypes`) |
| `OrganizationId` | L'organisation à laquelle le changement appartient. Toujours renseigné |
| `Version` | La version du sujet après le changement : strictement croissante par sujet, les trous sont permis. Une [restauration](backup-restore) la fait revenir en arrière |
| `OccurredAt` | Le moment où l'état que porte l'événement a été relu dans le store après l'écriture |
| `Organization` | Les champs de l'organisation, sur les événements `organization.*` et `organization.domain.*` |
| `Membership` | `UserId`, `Status`, `Roles` et `GroupRoles`, sur les événements `organization.member.*`. `EffectiveRoles()` donne les rôles qui comptent |
| `Domain` | `Domain` et `VerifiedAt`, sur les événements `organization.domain.*` |

Un **sujet** est une organisation (par son id) ou une appartenance (par l'id de l'organisation et l'id de l'utilisateur). Les versions se comptent par sujet : les événements de l'organisation partagent un compteur, et ceux de chaque membre en ont un chacun.

| `Type` | Déclenché lorsque | Porte |
|---|---|---|
| `organization.created` | une organisation est créée | `Organization` après le changement |
| `organization.updated` | un champ de l'organisation change, un domaine est ajouté, ou les champs d'un domaine changent (y compris un `VerifiedAt` annulé ou réestampillé) | `Organization` après le changement |
| `organization.deleted` | une organisation est supprimée | `Organization` telle qu'elle était |
| `organization.member.invited` | une appartenance devient `invited` (à partir de l'absence, de `active` ou de `suspended`) | `Membership` après le changement |
| `organization.member.joined` | une appartenance devient `active` (à partir de l'absence, de `invited` ou de `suspended`) | `Membership` après le changement |
| `organization.member.suspended` | une appartenance devient `suspended` | `Membership` après le changement |
| `organization.member.removed` | une appartenance est supprimée, ou un annuaire la marque `removed` | `Membership` telle qu'elle était avant la suppression |
| `organization.member.roles_changed` | l'ensemble des rôles qui comptent (`EffectiveRoles()`) change et le statut non | `Membership` après le changement |
| `organization.domain.verified` | `VerifiedAt` d'un domaine passe de null à une valeur, ou un domaine est ajouté déjà vérifié (`organization.updated` est alors aussi déclenché) | `Organization` après le changement, et `Domain` tel que vérifié |
| `organization.domain.removed` | un domaine est retiré de l'organisation | `Organization` après le changement, et `Domain` tel qu'il était (il n'y a pas d'état après) |

Ce sont les types d'événements. Ce ne sont pas les actions d'audit : `organization.domain_verified` est la ligne d'audit qu'écrit la vérification d'un domaine, `organization.domain.verified` est l'événement.

Le type que déclenche un changement se décide d'après l'état avant et après une écriture dans le store. Un changement de statut qui modifie aussi les rôles déclenche le seul événement de statut, qui porte les nouveaux rôles. Une écriture qui ne change rien ne déclenche rien. Exception : lorsqu'une autre instance écrit la même organisation ou la même appartenance pendant qu'une écriture est en cours, celle-ci déclenche un événement portant l'état enregistré même si elle n'a rien changé, afin que l'événement de l'autre instance ne reste pas le dernier mot. Une écriture sur une organisation peut déclencher `organization.updated` en même temps que des événements de domaine ; une écriture dont les seuls changements sont des vérifications ou des retraits de domaines (et `UpdatedAt`) déclenche ces seuls événements de domaine ; une écriture qui ne change que `UpdatedAt` ne déclenche rien. Les domaines sont appariés par leur nom, et `CreatedAt` et `UpdatedAt` sont de la tenue de comptes que la comparaison ignore.

### Garanties de remise {#delivery-guarantees}

- **Enregistré avant la remise.** L'événement est écrit dans le store d'événements avant que le récepteur n'en ait connaissance, et il n'est transmis qu'une fois le changement lui-même stocké. Une écriture qui échoue, ou dont le processus meurt en route, ne produit aucun événement, sauf si l'état stocké a bel et bien changé : passé `PendingTimeout`, le distributeur compare l'état actuel de l'organisation ou de l'appartenance à son état avant l'écriture et enregistre un événement s'ils diffèrent.
- **Au moins une fois.** Un événement n'est marqué comme remis qu'une fois `DeliverAsync` revenu. Un récepteur qui lève une exception reçoit le même événement de nouveau après une attente (`RetryInitialDelay`, doublée jusqu'à `RetryMaxDelay`), et les événements suivants attendent derrière lui. Aucun n'est sauté, donc aucun n'est perdu ; le store conserve un événement remis pendant `Retention`.
- **Dans l'ordre de validation.** Les événements sont remis un par un dans l'ordre où ils ont été validés dans le store, par un seul distributeur. Lorsque le clustering est configuré, seul le leader distribue. Sans lui, chaque instance distribue, ce qui peut remettre un événement deux fois sans jamais en perdre un.
- **Éventuellement remis deux fois.** Un plantage après que le récepteur a pris un événement et avant qu'il soit marqué comme remis, une bascule, ou une seconde instance le remet de nouveau, avec le même `Id`.

Les écritures d'écrivains concurrents sur un même sujet reçoivent des versions croissantes, et la version la plus élevée porte l'état stocké le plus récent, quel que soit l'événement qui atteint un consommateur en premier.

### Appliquer les événements dans un consommateur {#applying-events-in-a-consumer}

Traitez `DeliverAsync` comme idempotent. Ignorez un événement dont vous avez déjà appliqué l'`Id`, et conservez pour chaque sujet l'état de la `Version` la plus élevée appliquée ; un événement de version inférieure ou égale pour le même sujet est un état plus ancien et ne change rien. Le consommateur reste ainsi sur l'état le plus récent, que l'événement arrive deux fois ou dans le désordre. Les versions peuvent sauter des numéros et ne font que croître tant qu'aucune sauvegarde n'est restaurée, n'en attendez donc jamais une qui manque.

**Une restauration fait revenir les versions en arrière.** Restaurer une sauvegarde ramène les versions, avec le reste des données, à ce qu'elles étaient lorsqu'elle a été prise ; les changements suivants sont donc numérotés à partir de là et peuvent être inférieurs ou égaux à la version la plus élevée que vous détenez. Après une restauration, abandonnez vos repères de version appliquée et relisez l'état actuel des organisations et des membres avant d'appliquer d'autres événements.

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

`TryAdvanceAsync` est ici la méthode propre à l'hôte : une comparaison et un échange atomiques de la version la plus élevée appliquée du sujet. Une suppression porte l'état tel qu'il était ; appliquez-la comme une suppression et retenez sa version, afin qu'un événement plus ancien du sujet arrivé plus tard ne la fasse pas revenir.

### Où les événements sont stockés {#where-events-are-stored}

Chaque fournisseur conserve les événements dans son propre store, en implémentant `IOrganizationEventStore` (`Authagonal.Core.Stores`) : Azure Table Storage dans `Authagonal.AzureProvider`, DynamoDB dans `Authagonal.AwsProvider`, et Postgres et SQLite dans `Authagonal.SqlProvider`. Le store conserve les entrées en attente, un compteur de version par sujet, les événements validés avec leurs marques de remise et une séquence de validation commune à tout le store. Le compteur de version est incrémenté par une seule écriture atomique (une mise à jour contrôlée par ETag sur Azure, un `UpdateItem` avec `ADD` sur DynamoDB, une seule instruction `UPDATE` sur SQL), et la validation d'un événement est idempotente d'après son `Id`.

**Ses tables ne sont créées que lorsque les événements sont activés.** Chaque fournisseur enregistre son store d'événements à côté de ses stores d'organisations, mais ne crée les tables du store qu'à sa première utilisation, que seuls les décorateurs et le distributeur provoquent. Un hôte qui n'appelle jamais `AddAuthagonalOrganizationEvents` n'obtient aucune nouvelle table, aucun décorateur et aucun service hébergé. Un hôte doté d'un store à lui implémente l'interface et l'enregistre en singleton avant l'appel.

### Lire les événements d'une organisation {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` répond avec les événements enregistrés d'une organisation, du plus récent au plus ancien (l'inverse de l'ordre de leur validation, jamais ordonnés par `OccurredAt` ni par `Version`), sous la forme `{ "items": [...], "nextCursor": "..." }`, paginés comme [Lister les membres](admin-api#list-members) et derrière la même autorisation d'administration. Elle répond `404` lorsque les événements ne sont pas activés. Voir [API d'administration](admin-api#list-organization-events). Le `404` lorsque les événements ne sont pas activés porte l'erreur `organization_events_not_enabled`. Les événements d'une organisation supprimée restent lisibles, le plus récent d'abord, jusqu'à leur purge ; `organization_not_found` n'est renvoyé que pour un identifiant sans organisation, sans curseur et sans événements.

## Rôles propres à une organisation {#organization-scoped-roles}

`OrganizationMembership.Roles` contient les rôles qu'un utilisateur détient **au sein de** cette organisation. Les noms proviennent du catalogue de rôles existant du locataire : un éditeur déclare « Auditor » une seule fois, et chaque client l'attribue à ses propres collaborateurs.

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` contient ceux que donnent les [groupes SCIM](scim#groups) de l'organisation. Il est conservé à part, de sorte qu'enregistrer `Roles` ne rende jamais permanent le rôle d'un groupe. `EffectiveRoles()` réunit les deux, et c'est ce qui compte partout où cette section parle de rôles.

Ils sont réunis dans la revendication `roles` avec les rôles attribués directement à l'utilisateur et ceux accordés par l'appartenance à des groupes SCIM, sous le même contrôle de scope `roles`. Un serveur de ressources n'a pas besoin de savoir si un rôle a été accordé à l'échelle du locataire ou par organisation, mais il **doit** lire `org_id` en même temps que `roles`, car le même nom de rôle signifie désormais « dans cette organisation ».

Quatre règles l'encadrent :

- **Seule une organisation sélectionnée explicitement apporte des rôles** : celle que désigne le paramètre `organization` ou une restriction de client à une seule entrée. Une organisation héritée de `AuthUser.OrganizationId` n'en apporte aucun, selon la même asymétrie que le contrôle d'appartenance.
- **Seule une appartenance `active` apporte des rôles.** Un membre invité qui n'a pas accepté, ou suspendu, n'accorde rien, exactement comme il n'autorise rien.
- **Les rôles ne franchissent jamais les organisations.** Ils sont lus dans la ligne d'appartenance indexée par l'organisation sélectionnée : un rôle détenu dans l'une ne peut pas atteindre un jeton émis pour une autre.
- **Les préfixes réservés sont retirés.** Un rôle commençant par `tenant:` ou `platform:` est écarté lors de la réunion et journalisé au niveau Warning. Une ligne d'appartenance est une donnée relevant du client : une appartenance capable d'accorder `tenant:admin` transformerait « peut gérer ma propre organisation » en « peut administrer le locataire ». Les rôles attribués directement et les correspondances groupe SCIM→rôle à l'échelle du locataire, qui ne lisent jamais les groupes d'une organisation, ne sont pas concernés : ils sont écrits par un opérateur via une interface d'administration authentifiée, c'est-à-dire l'autorité dont une ligne d'appartenance ne dispose pas.

Les rôles sont relus dans la ligne d'appartenance à chaque rotation de rafraîchissement : les modifier atteint donc une session en cours à son prochain rafraîchissement.

Les rôles à l'échelle du locataire sont **réunis avec** ceux de l'organisation, et non remplacés par eux : `tenant:admin` est une autorité sur le portail et survit à la sélection d'une organisation.

### Member, Administrator et AccountOwner {#member-administrator-and-accountowner}

Une application dont les organisations ont des membres ordinaires, des administrateurs et un propriétaire conserve ces rôles ici, sans modèle de rôles propre : les noms de rôle `Member`, `Administrator` et `AccountOwner` sont écrits dans `OrganizationMembership.Roles` comme n'importe quel autre rôle propre à une organisation, et parviennent au claim `roles` d'un membre qui se connecte pour cette organisation selon les quatre règles ci-dessus.

```csharp
membership.Roles = ["AccountOwner"];
```

La bibliothèque ne donne aucun sens propre à ces trois noms : elle ne les vérifie pas, ne les hiérarchise pas et ne laisse aucun d'eux en impliquer un autre ; un membre qui doit détenir à la fois `Administrator` et `AccountOwner` a donc les deux dans la liste. Ce que chacun autorise relève du serveur de ressources. Une modification des rôles d'un membre par l'[API d'administration](admin-api#update-member) (ou par tout autre écrivain) déclenche `organization.member.roles_changed` lorsque les [événements](#organization-events) sont activés.

### Scopes soumis à des rôles à l'autorisation {#role-gated-scopes-at-authorize}

Un scope doté de `Scope.AllowedRoles` n'est accordé qu'à un utilisateur qui détient l'un de ces rôles. Sur `/connect/authorize`, le contrôle s'applique aux rôles que portera le jeton du code dans `roles` : les rôles propres du compte et, seulement lorsqu'une organisation est **sélectionnée explicitement** (le paramètre `organization`, une connexion SSO propre à une organisation, ou un client restreint à exactement une organisation ; voir [Priorité](#precedence)), ceux qu'accorde une association de groupe SCIM, plus ceux de l'appartenance `active` à celle-ci. Sans organisation sélectionnée, le contrôle ne voit que les rôles propres du compte. Un scope soumis à `Administrator` ou à `AccountOwner` est donc accordé à l'autorisation à un membre qui détient ce rôle dans l'organisation sélectionnée, comme il l'est déjà au rafraîchissement. Les mêmes quatre règles s'appliquent : une organisation héritée de `AuthUser.OrganizationId` n'en apporte aucun, un membre invité ou suspendu n'en apporte aucun, une organisation désactivée ou que le client ne peut pas utiliser n'en apporte aucun, et un rôle à préfixe réservé est retiré. La deuxième règle a une exception : une appartenance absente ou `invited` d'un utilisateur que l'[appartenance automatique](#verified-domains-and-automatic-membership) rejoindra à la résolution du sujet compte les rôles que portera la ligne rejointe (aucun pour une ligne absente, les rôles proposés pour une ligne invitée), calculés en mémoire et jamais écrits, de sorte que le contrôle et le jeton ne peuvent pas diverger.

La consultation ne fait que lire. Elle ne s'exécute que lorsque les rôles propres du compte coûtent déjà un scope demandé ; un hôte dont les scopes ne nomment aucun rôle d'organisation ne lit donc rien de plus et ne voit aucune différence. Elle n'écrit, ne refuse et ne lève jamais d'exception : l'appartenance automatique et chaque refus restent là où ils étaient, à la résolution du sujet. Un scope auquel l'utilisateur n'a toujours pas droit est écarté, ou la requête est refusée avec `access_denied` si aucun scope demandé ne subsiste. Le [flux d'appareil](#device-flow) n'a ni paramètre `organization` ni connexion SSO, mais un client d'appareil restreint à exactement une organisation la sélectionne (voir [Priorité](#precedence)) ; aux deux contrôles de l'appareil (l'écran d'approbation et l'approbation elle-même), aux rôles de l'approbateur s'ajoutent donc, comme à l'autorisation, ceux qu'accorde une association de groupe SCIM et ceux de son appartenance `active` à cette organisation. Un client d'appareil sans restriction, ou restreint à plusieurs organisations, n'en sélectionne aucune et ses contrôles ne voient que les rôles propres du compte.

## Sélectionner une organisation dans une requête d'autorisation {#selecting-an-organization-on-an-authorization-request}

Envoyez `organization` avec le slug ou l'identifiant d'une organisation :

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

La valeur doit correspondre à `^[A-Za-z0-9._~-]{1,200}$` (l'ensemble des caractères non réservés de la RFC 3986) ; toute autre valeur donne `invalid_request`. Sa résolution dépend de sa casse :

- **Au moins une majuscule → résolue uniquement comme identifiant, à l'identique.** Les slugs sont uniquement en minuscules : une telle valeur ne peut donc pas en être un. La mettre en minuscules et interroger quand même l'index des slugs reviendrait à demander « le slug d'une organisation est-il la forme en minuscules de cet identifiant ? », et si c'était le cas, un appelant désignant un identifiant se verrait remettre un autre client.
- **Entièrement en minuscules → d'abord comme slug, puis comme identifiant.** Elle peut être l'un ou l'autre, et c'est généralement un slug qu'envoie une partie de confiance. C'est sans ambiguïté, car un store refuse qu'un identifiant et un slug partagent une valeur.

`org_slug` et `org_id` sont acceptés comme alias : les deux circulent chez d'autres fournisseurs, et ignorer en silence celui que ce serveur n'a pas retenu serait pire que d'accepter les deux. En envoyer deux qui désignent des organisations *différentes* est refusé avec `invalid_request` : la requête signifie deux choses, et quel que soit le choix du serveur, la partie de confiance aurait été informée de l'autre. Répéter l'un des trois est refusé pour la même raison que `redirect_uri`.

Le paramètre survit à l'aller-retour par l'interface de connexion, car l'URL d'autorisation entière est transmise en tant que `returnUrl`. Il fonctionne aussi avec les [Pushed Authorization Requests](par) sans travail supplémentaire : l'endpoint PAR stocke chaque champ qu'il reçoit, et `/connect/authorize` lit le contenu poussé au lieu de la chaîne de requête.

### Ordre de priorité {#precedence}

L'organisation est résolue dans cet ordre :

1. **Lors d'un rafraîchissement, l'organisation pour laquelle l'octroi a été émis.**
2. **L'organisation pour laquelle une [connexion SSO limitée à une organisation](self-service-sso#organisation-scoped-connections) a authentifié cette session.** C'est la seule source de cette liste qui ait été *prouvée* plutôt qu'affirmée par un appelant : l'utilisateur s'est connecté auprès d'un IdP qui appartient à exactement une organisation. Une requête qui en désigne une autre est refusée avec `access_denied` au lieu de recevoir discrètement un jeton pour l'autre.
3. **Le paramètre `organization`.**
4. **`OAuthClient.RestrictedToOrganizationIds`, lorsqu'il contient exactement une entrée.** Une application propre à un client désigne son organisation une seule fois, à l'enregistrement, et sa partie de confiance n'envoie jamais de paramètre. C'est la forme que veulent la plupart des produits à instance unique par client.
5. **`AuthUser.OrganizationId`** : l'organisation stockée sur le compte lui-même.

Les règles 1 à 4 sont des sélections *explicites* et doivent satisfaire le contrôle d'appartenance. La règle 5 n'exige pas d'appartenance : l'enregistrement du compte constitue lui-même l'affirmation d'appartenance, et en exiger une seconde bloquerait tous les utilisateurs préexistants dès la création de l'organisation correspondante. Une appartenance `suspended` ou `removed` l'emporte sur l'enregistrement ; une appartenance `invited` non, de sorte qu'un `OrganizationId` du compte qu'aucun retrait n'a effacé continue de valoir pour une personne également invitée. Un membre `suspended` ou `removed` n'hérite de rien depuis `AuthUser.OrganizationId` (le jeton ne porte pas d'`org_id`), et la suppression d'une appartenance, par l'API d'administration ou `OrganizationOperations`, efface aussi l'`OrganizationId` du compte lorsqu'il désigne cette organisation, puisqu'une ligne supprimée ne peut pas être distinguée d'une ligne qui n'a jamais existé. Un hôte qui supprime des lignes d'appartenance directement via `IOrganizationMembershipStore` doit effacer le champ lui-même.

Retirer un membre note sur le compte ce que le retrait a enlevé. L'`OrganizationId` est rétabli dès que l'appartenance de la personne est de nouveau `active` (ajout par l'API des membres ou l'annuaire de l'organisation, activation par ceux-ci, adhésion par un domaine vérifié ou par une connexion via la connexion propre à l'organisation, ou acceptation d'une invitation), sauf si le compte en a reçu un autre entre-temps. La rajouter avec le statut `invited` ou `suspended` laisse le champ vide et conserve la note jusque-là. Une suspension ne compte que pour l'organisation où elle se trouve : quand une ancienne valeur désigne deux organisations, une appartenance active à l'une d'elles permet au compte de la conserver, et retirer la personne de l'autre la laisse en place. Quand l'ajout et le retrait d'une même personne s'exécutent en même temps, le champ suit l'appartenance qui reste : sans appartenance, le compte ne garde pas l'organisation. Une ancienne valeur qui désignait deux organisations, et que le retrait des deux a enlevée, est rétablie en rajoutant la personne à l'une ou l'autre.

Les notes sont des attributs personnalisés du compte. Il les conserve pour les 20 organisations dont la personne a été retirée le plus récemment. Pour une plus ancienne, un nouvel ajout ne rétablit rien et la création par son annuaire répond `409`. Il en va de même quand les attributs personnalisés du compte ne laissent pas de place à une note (plus de 32 500 caractères en JSON tel qu'il est stocké, les caractères non ASCII comptant pour les séquences d'échappement de six caractères sous lesquelles ils sont écrits ; plus de 24 000 sur Azure Table avec un chiffreur de champs) : le retrait se fait sans elle et un avertissement est journalisé, il vide tout de même `OrganizationId`, et rajouter la personne ne le restaure pas. Lorsque la valeur que le retrait a enlevée ne désigne plus l'organisation, comme lorsqu'une organisation rattachée à une ancienne valeur par son nom d'affichage a été renommée depuis, le compte reçoit à la place l'identifiant de l'organisation.

Une application de [provisionnement](provisioning) qui renvoie une organisation l'attribue. Un compte sans `OrganizationId` prend celle qu'une application renvoie, et une application qui n'a pas encore provisionné l'utilisateur est toujours interrogée plus tard, par exemple lorsqu'un client qui l'exige est autorisé pour la première fois. Ainsi, une application qui renvoie encore l'organisation pour un membre supprimé remet l'étiquette : supprimez le membre là aussi.

Avant que quiconque se soit authentifié (découverte du domaine d'origine, liste des fournisseurs de la page de connexion, `/sso-check`), il n'y a ni utilisateur ni octroi : les règles 3 et 4, puis `ITenantContext.OrganizationId`, sont donc résolues seules. Voir [Connexions limitées à une organisation](self-service-sso#organisation-scoped-connections).

## Restreindre un client à une organisation {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

Chaque entrée doit correspondre à la forme d'identifiant d'organisation `^[A-Za-z0-9._~-]{1,200}$` ; l'API d'administration répond `400 invalid_request` pour une entrée vide ou mal formée, car une restriction qui liste un identifiant qu'aucun paramètre `organization` ne peut envoyer ne correspond à rien, et une restriction qui ne correspond à rien refuse toutes les requêtes. Une liste `null` est normalisée en liste vide.

Une liste vide (ce qu'ont tous les clients existants) signifie aucune restriction. Une requête dont l'organisation ne figure pas dans la liste est refusée avec `access_denied`. Une liste d'une seule entrée sélectionne aussi l'organisation, selon la règle 4 ci-dessus. Une liste de plusieurs entrées restreint sans sélectionner : la requête doit tout de même en désigner une, sinon elle est refusée avec `account_selection_required`.

## Organisations sur la page de connexion {#organizations-on-the-login-page}

Tant que personne n'est connecté, il n'y a pas d'utilisateur : la page de connexion doit donc déduire de la requête elle-même pour quelle organisation elle est affichée. `PreAuthOrganizationResolver` le fait pour la page de connexion dans l'ordre ci-dessous ; la première règle qui désigne une organisation l'emporte.

1. **Un rattachement d'hôte faisant autorité.** L'hôte a rattaché le domaine de la requête à une organisation et déclaré ce rattachement comme faisant autorité (voir [Rattacher un hôte à une organisation](#pinning-a-host-to-an-organization)). Un rattachement qui ne désigne aucune organisation existante (une organisation supprimée) n'en est pas un : la résolution se poursuit. La page de connexion le fait silencieusement ; seul le contrôle effectué sur `/connect/authorize` et `/connect/par` journalise un avertissement.
2. **`organization` sur `/accept-invite` uniquement.**
3. **L'organisation de la demande d'autorisation** : `organization`, `org_slug` ou `org_id` dans la query de `returnUrl`, ou dans la demande poussée que désigne son `request_uri` ; les paramètres et le client de cette demande remplacent alors ceux de la demande extérieure.
4. **L'unique entrée de `RestrictedToOrganizationIds` d'un client activé.**
5. **Un rattachement qui ne fait pas autorité**, en dernier.

Chaque nom est résolu d'abord comme slug, puis comme id, comme dans [Sélectionner une organisation dans une demande d'autorisation](#selecting-an-organization-on-an-authorization-request). Cette résolution ne vérifie pas que l'organisation est activée : la page de connexion d'une organisation désactivée affiche donc toujours sa personnalisation, tandis que le point de terminaison d'autorisation la refuse toujours. Tout échec se résout en « aucune organisation », jamais en page d'erreur.

### Rattacher un hôte à une organisation {#pinning-a-host-to-an-organization}

Un hôte déclare faisant autorité l'organisation qu'il a résolue pour une requête en renvoyant `true` depuis `ITenantContext.OrganizationIdIsAuthoritative`, un membre d'interface à implémentation par défaut qui vaut `false`. Un rattachement ne fait autorité que si cette valeur est `true` et que `OrganizationId` n'est pas vide. Un hôte qui ne définit ni l'un ni l'autre se comporte comme avant : le rattachement passe en dernier, comme la règle 5 ci-dessus.

Le serveur autonome n'exige aucun code. Associez chaque nom d'hôte à l'**id** d'une organisation (pas à un slug) sous `Organizations:PinnedHosts` :

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

ou, sans fichier :

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

L'hôte est comparé sans distinction de casse au nom d'hôte de la requête, et le port est ignoré. Une entrée correspondante définit `OrganizationId` et lui donne autorité ; sans entrée, ou sans section, rien ne change. Un id qui ne désigne aucune organisation est un rattachement orphelin, traité comme ci-dessus.

### Ce qu'impose un rattachement faisant autorité {#what-an-authoritative-pin-enforces}

Sous un rattachement faisant autorité, `/connect/authorize` et `POST /connect/par` (et aucun autre point de terminaison) sont limités à l'organisation rattachée :

- À une requête qui ne désigne aucune organisation (`organization`, `org_slug` ou `org_id`), on ajoute `organization=<id rattaché>` : à la query, ou, pour PAR, au corps du formulaire. Pour une demande d'autorisation qui porte un `request_uri`, le rattachement s'applique aux paramètres de la demande enregistrée qu'il désigne : si elle ne désigne aucune organisation, elle reprend avec l'organisation rattachée, et si elle en désigne une autre, elle est refusée comme indiqué ci-dessous. Ces noms de paramètres sont comparés sans tenir compte de la casse.
- Une requête qui désigne l'organisation rattachée, par slug ou par id, passe.
- Une requête qui désigne toute autre organisation, ou une organisation inexistante, est refusée, jamais redirigée :

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- PAR n'est lu que si son corps est `application/x-www-form-urlencoded` ; tout autre corps est refusé. Une longueur déclarée supérieure à 32 KiB est laissée au point de terminaison, qui répond 413 ; un corps sans longueur déclarée est lu jusqu'à 32 KiB et refusé au-delà. Le corps est restauré après lecture.

Les refus que les points de terminaison opposaient déjà une fois l'organisation choisie (pas d'appartenance, restriction de client, organisation désactivée) ne changent pas.

### Personnalisation par organisation {#organization-branding}

`OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)` fusionne champ par champ `Organization.BrandingJson` avec la personnalisation située en dessous. Sur une page de connexion, c'est celle du locataire, surmontée du [jeu de personnalisation](branding#branding-sets) du client lorsque la page en a un. Elle renvoie un nouveau `JsonObject` et ne modifie pas son entrée. Les règles :

- Une clé nulle ou absente hérite de la valeur en dessous.
- Les clés inconnues sont ignorées. Les clés sont comparées sans distinction de casse.
- Une valeur d'un type JSON incorrect pour sa clé conserve la valeur en dessous pour cette seule clé.
- `languages` remplace la liste en dessous ; elle n'est pas fusionnée.
- Un `BrandingJson` mal formé, ou qui n'est pas un objet JSON, ne change rien.
- Une organisation ne peut pas définir `showRegistration` ; il conserve toujours la valeur en dessous.

Les clés qu'une organisation peut définir sont les options de personnalisation de l'application de connexion (voir [Personnalisation](branding)) et les cinq couleurs d'e-mail (`emailBg`, `emailHeaderColor`, `emailCardBg`, `emailFooterColor`, `emailLogoBg`).

### La charge utile d'amorçage de la connexion {#the-login-boot-payload}

`LoginBootPayloadBuilder` effectue une résolution pour la page de connexion et renvoie `{ branding, providers, organization }` : la personnalisation fusionnée (celle du locataire, puis le [jeu de personnalisation](branding#branding-sets) du client, puis celle de l'organisation), la liste des fournisseurs de cette organisation, et `organization` sous la forme `{ id, slug, name }` ou `null`. `MapAuthagonalLoginFallback()` sert l'`index.html` de l'application de connexion avec cette charge utile intégrée sous la forme `<script type="application/json" id="authagonal-boot">` juste avant `</head>` ; le serveur autonome l'appelle. Voir [Personnalisation](branding#organisation-name).

## Les revendications {#the-claims}

Dans le jeton d'identité comme dans le jeton d'accès :

| Revendication | Valeur | Scope |
|---|---|---|
| `org_id` | `Organization.Id` | aucun ; toujours présent lorsque le sujet a une organisation |
| `org_slug` | `Organization.Slug` | aucun ; toujours présent lorsque l'organisation est un enregistrement réel |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` et `org_slug` ne sont délibérément pas soumis à un scope.** Ce sont des éléments du contexte d'autorisation, pas des données de profil : ils indiquent pour quel client le jeton peut agir, ce qui est la première chose que vérifie un serveur de ressources multi-clients, avant même d'avoir décidé si un nom l'intéresse, et souvent sur un jeton qui n'a demandé aucun profil. Sous un contrôle `profile`, un client purement API ne demandant que `openid` recevait un jeton sans organisation, ce qui se lit comme « n'appartient à personne » : le serveur de ressources soit refuse un appelant légitime, soit traite le jeton comme non limité et sert à partir de lui les données de tous les clients. Le second échec est silencieux, et c'est celui qui compte.

Les délivrer sans contrôle ne divulgue rien que le client n'ait déjà établi : il a choisi l'organisation, ou il est restreint à une seule. `org_name` conserve le contrôle `profile` car il relève de la présentation, et rien ne devrait s'appuyer sur lui pour autoriser.

Un compte sans organisation n'émet aucune des trois : un jeton qui ne portait auparavant aucune revendication d'organisation n'en porte toujours aucune.

Les trois sont réservés : ni la liste `UserClaims` d'un scope ni un attribut utilisateur personnalisé ne peuvent les produire ou les surcharger. C'est surtout important pour `org_slug`, la clé stable qu'une partie de confiance compare à l'instance client qu'elle sert. Un `org_slug` auto-déclaré dicterait le résultat de cette comparaison.

Un compte portant un identifiant d'organisation qui ne correspond à aucun enregistrement n'émet que `org_id`. L'absence de `org_slug` signifie « il n'y a pas de slug », jamais « valeur retenue ».

**Validez `org_id` dans votre application :**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo, introspection et échange de jetons {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** renvoie `org_id`, `org_slug`, `org_name` et `roles` à partir du **jeton présenté**, et non de l'enregistrement de l'utilisateur. `org_id` et `org_slug` sont renvoyés chaque fois que le jeton les porte et que l'organisation vaut toujours pour la personne (voir [Rafraîchissement](#refresh)), sans contrôle de scope, pour la même raison qu'ils n'y sont pas soumis dans le jeton lui-même ; `org_name` nécessite `profile`. C'est la seule source qui puisse être exacte dès lors qu'un utilisateur peut appartenir à plusieurs organisations : le compte porte une valeur par défaut, tandis que le jeton désigne l'organisation pour laquelle l'octroi a effectivement été émis. Les champs de profil (`email`, `name`, `phone_number`) restent à jour : ce sont les informations actuelles du sujet, et c'est précisément le rôle de userinfo.

Ainsi, réétiqueter un compte ne change pas ce que userinfo dit d'un jeton déjà émis, et un utilisateur connecté à l'organisation B ne se voit jamais annoncer `org_id` A par le serveur même qui a placé B dans son jeton d'identité.

**`/connect/introspect`** inclut `org_id` et `org_slug` lorsque le jeton les porte et que l'organisation vaut toujours pour la personne. Un serveur de ressources qui valide lui-même le JWT les lit dans le jeton ; celui qui procède plutôt par introspection obtient désormais la même réponse.

**L'échange de jetons RFC 8693** reporte `org_id`, `org_slug` et `org_name` du jeton sujet sur le jeton échangé, et applique les `RestrictedToOrganizationIds` du client **qui effectue l'échange** : un client enregistré pour servir un seul client final ne peut pas échanger le jeton d'un autre client final, ni un jeton qui ne porte aucune organisation. Comme `org_id` n'est pas soumis à un scope, ce contrôle fonctionne aussi pour un jeton de serveur de ressources émis sans le scope `profile` : avec l'ancien contrôle, un tel jeton paraissait sans attribution, et un client restreint se voyait refuser son propre trafic. Un refus donne `invalid_target`, comme les autres refus de politique de cible sur ce chemin. Un échange est une projection d'une session existante, et une projection qui perdrait l'organisation pour laquelle elle agit serait sans attribution plutôt que plus restreinte. Le `ITokenExchangeSubjectTransformer` d'un hôte peut toujours rattacher délibérément l'échange à une autre organisation (c'est l'objet des échanges liés à un contexte), mais il doit le faire explicitement.

Une organisation que le transformateur rattache, c'est-à-dire une organisation qu'il place sur le sujet et qui diffère de celle que le sujet portait lorsqu'il lui a été remis, relève de la décision de l'hôte et non de la question de savoir si elle vaut pour la personne, et le jeton échangé le consigne dans la revendication `org_bound_by_host`. `/connect/userinfo` et `/connect/introspect` indiquent l'organisation d'un tel jeton telle que le jeton la donne, sans la vérification d'appartenance décrite plus haut : y compris lorsque l'organisation exige une appartenance que la personne n'a pas, et lorsque l'identifiant n'a aucun enregistrement d'organisation. **Il revient à l'hôte de mettre fin à une organisation rattachée** : rien de ce qui est fait à une appartenance ou à l'organisation ne la retire des réponses concernant un jeton déjà émis, qui la nomme jusqu'à son expiration ou sa révocation. Aucun attribut personnalisé, aucune revendication de scope, aucun attribut du transformateur et aucun client ne peut placer cette revendication sur un jeton ni l'en retirer, et aucun des deux points de terminaison ne la renvoie. Elle n'est pas posée lorsque le transformateur laisse l'organisation telle qu'elle était. C'est le transformateur qui définit le slug et le nom de l'organisation qu'il rattache : un `org_slug` ou un `org_name` qu'il laisse tel qu'il lui a été remis est absent du jeton échangé. Cela se juge à la valeur : lorsque l'organisation rattachée porte exactement le même nom que celle qui a été remise, le jeton ne porte donc pas d'`org_name`. Les rôles et les groupes restent tels qu'ils ont été remis, y compris ceux détenus dans l'organisation dont on s'est détaché ; un transformateur qui rattache une autre organisation les définit donc lui-même. Un nouvel échange d'un tel jeton ne reprend pas la revendication : l'appartenance est relue, comme pour tout jeton sujet, de sorte qu'une organisation qui ne vaut pas pour la personne y est abandonnée, à moins que le transformateur ne la rattache à nouveau.

Un échange ne donne, pour l'organisation, que ce qu'un rafraîchissement du jeton sujet donnerait à cet instant : l'adhésion est donc relue. Lorsque la personne a depuis été suspendue ou retirée de l'organisation, que l'organisation a été désactivée ou supprimée, ou qu'elle exige une adhésion pour les jetons et que la personne n'en a plus, le nouveau jeton ne porte ni `org_id`, ni `org_slug`, ni `org_name`, et un client restreint à des organisations est refusé avec `invalid_target`. Les rôles et les groupes que le compte n'a plus sont omis, de même qu'un scope ouvert uniquement à un rôle qu'il n'a plus ; une requête qui nomme un tel scope est refusée avec `invalid_scope`. La vérification est `IOidcSubjectResolver.ResolveExchangeStandingAsync` : le résolveur du magasin d'utilisateurs de la bibliothèque l'implémente, et un hôte qui a son propre résolveur l'implémente aussi, faute de quoi ses échanges recopient ces claims du jeton sujet sans les vérifier.

## Rafraîchissement {#refresh}

L'organisation pour laquelle un octroi a été émis est conservée à chaque rotation de rafraîchissement, et revérifiée à chaque fois. Trois changements prennent donc effet à la rotation suivante, sans attendre la fin de la durée de vie du rafraîchissement :

- la suppression ou la suspension d'une appartenance,
- la désactivation d'une organisation (`Enabled = false`),
- la restriction des `RestrictedToOrganizationIds` d'un client.

**Chacun refuse le rafraîchissement ; aucun ne révoque l'octroi.** Le jeton de rafraîchissement présenté n'est pas consommé et la famille reste intacte : la chaîne reste refusée tant que la condition persiste et reprend dès qu'elle cesse : rétablir une appartenance ou réactiver une organisation fait revenir la session sans nouvelle connexion. L'octroi expire toujours au terme de sa propre durée de vie absolue. C'est le même comportement que pour un utilisateur désactivé, dont les rafraîchissements sont refusés tant que `IsActive` vaut false.

Le premier des trois comporte une exception. Une organisation dont [`RequireMembershipForTokens`](#turning-the-membership-gate-off) est désactivé ne refuse rien au titre d'une appartenance : lorsqu'elle a été sélectionnée explicitement, les nouveaux jetons et les rafraîchissements la désignent toujours pour une personne qui a depuis été suspendue ou retirée, sans les rôles de l'appartenance. `/connect/userinfo` et `/connect/introspect` l'omettent tant qu'une ligne `suspended` ou `removed` est enregistrée ; après un retrait qui a supprimé la ligne, ils continuent de l'indiquer.

Pour mettre réellement fin à une session, révoquez l'octroi : `POST /connect/revocation` avec le jeton de rafraîchissement, ou `GrantRevocation` côté hôte. Désactiver une organisation est un contrôle d'accès, pas une révocation.

Un octroi qui a simplement hérité de l'organisation du compte est en revanche redéterminé à chaque rotation : réétiqueter un compte prend donc toujours effet. Il en va de même pour une suspension ou une suppression : le rafraîchissement réussit et les nouveaux jetons ne portent pas d'`org_id`. Un client restreint à deux organisations ou plus fait exception : sans organisation restant à déduire, rien ne permet de choisir entre elles, et le rafraîchissement est refusé avec `400 invalid_grant` tant que cette situation dure.

Une suspension ou un retrait ne modifie pas les jetons d'accès déjà émis : un serveur de ressources qui vérifie lui-même un jeton y lit `org_id` jusqu'à son expiration. `/connect/userinfo` et `/connect/introspect` relisent l'appartenance, comme le fait l'échange de jetons, et omettent `org_id`, `org_slug` et `org_name` dès que l'organisation ne vaut plus pour la personne, sauf si l'hôte l'a [rattachée lors d'un échange de jetons](#userinfo-introspection-and-token-exchange). Le jeton reste valide pour la personne. Pour un compte supprimé, userinfo refuse le jeton, et l'introspection le déclare toujours actif mais omet `org_id` et `org_slug` dans les mêmes conditions. Si votre hôte possède son propre `IOidcSubjectResolver`, implémentez-y `ResolveExchangeStandingAsync`. Sans cette méthode, userinfo et l'introspection indiquent l'organisation nommée dans le jeton, même après que la personne y a été suspendue ou en a été retirée.

**Changer d'organisation est une nouvelle requête d'autorisation**, pas un rafraîchissement. Rappelez `/connect/authorize` avec une autre `organization` ; la session existante est réutilisée, il n'y a donc pas de seconde connexion, et un nouvel octroi commence. Ne comptez pas sur l'endpoint de rafraîchissement pour changer d'organisation : il n'a ni agent utilisateur ni consentement, et l'octroi enregistre les scopes approuvés pour l'organisation pour laquelle il a été émis.

## Désactiver le contrôle d'appartenance {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

Activé par défaut. Désactivez-le pour un déploiement qui utilise les organisations pour la personnalisation et le routage plutôt que pour l'accès : toute personne capable de nommer l'organisation reçoit alors un jeton pour celle-ci. Une organisation dont l'appartenance est purement indicative n'est pas une frontière ; faites ce choix en connaissance de cause.

## Refuser une émission depuis un hook de l'hôte {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` se déclenche immédiatement avant que les octrois `authorization_code`, `refresh_token` et `device_code` n'émettent quoi que ce soit, avec le sujet résolu :

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

Lever une exception refuse l'émission avec `access_denied`, le message de l'exception servant de `error_description` ; lever plutôt une `ProtocolTokenException` permet de nommer votre propre erreur OAuth. Sur le chemin de rafraîchissement, le contrôle s'exécute **avant** la rotation : un refus laisse le jeton de rafraîchissement présenté non consommé et la famille intacte ; « pas maintenant » ne signifie pas « mettez fin à cette session ».

C'est un membre d'interface par défaut : un `IAuthHook` existant qui ne le surcharge pas n'est pas affecté. Les deux émissions agentiques (`client_credentials` et l'échange de jetons, chacun avec un profil d'agent) le déclenchent exactement comme auparavant.

## Refus {#refusals}

| Condition | Erreur |
|---|---|
| Deux sélecteurs désignant des organisations différentes | `invalid_request` |
| Un sélecteur répété | `invalid_request` (renvoyé directement, sans redirection vers `redirect_uri`) |
| L'organisation désignée n'existe pas | `access_denied` |
| L'organisation est désactivée | `access_denied` |
| Le client n'est pas autorisé pour cette organisation | `access_denied` |
| L'utilisateur n'est pas un membre actif (sélection explicite) | `access_denied` |
| Le client sert plusieurs organisations et la requête n'en désigne aucune | `account_selection_required` |

## Flux d'appareil {#device-flow}

L'octroi d'appareil n'a pas de requête d'autorisation pour transporter un paramètre : il se rabat donc sur la restriction du client, puis sur la valeur par défaut du compte. Un client d'appareil qui doit être rattaché à une seule organisation doit être enregistré avec un `RestrictedToOrganizationIds` à une seule entrée.

## Mettre à niveau un déploiement existant {#upgrading-an-existing-deployment}

Rien ne change tant qu'aucune organisation n'existe. Sans enregistrement :

- aucune requête ne peut sélectionner d'organisation,
- aucun contrôle d'appartenance n'entre en jeu,
- un compte portant un ancien `OrganizationId` continue d'émettre `org_id` à partir de l'enregistrement de l'utilisateur, exactement comme avant,
- un jeton émis pour un utilisateur sans organisation ne porte aucune des trois revendications,
- les scopes soumis à des rôles sont filtrés à l'autorisation sur les seuls rôles propres du compte, comme avant,
- aucun événement d'organisation n'est enregistré ni remis, et aucune table pour eux n'existe, tant qu'un hôte n'appelle pas `AddAuthagonalOrganizationEvents`.

Une appartenance supprimée par une version antérieure a laissé en place l'`OrganizationId` du compte, et un tel compte ne peut pas être distingué d'un compte qui n'a jamais eu d'appartenance. Pour qu'il cesse de porter cette organisation, rajoutez l'appartenance avec le statut `suspended`.

Une fois les organisations créées, accordez les appartenances **avant** de faire pointer un client ou une partie de confiance vers l'une d'elles : une sélection explicite exige une appartenance active, et un client dont les utilisateurs ont des enregistrements mais aucune appartenance sera refusé.

Les règles de connexion et les domaines d'inscription sont désactivés tant qu'on ne les configure pas. Sans eux, chaque connexion, inscription et réinitialisation de mot de passe répond comme avant, l'assertion `sign_in_method` de la session ne change aucun jeton, et une organisation ou une connexion stockée auparavant se lit sans règle et sans domaines d'inscription.

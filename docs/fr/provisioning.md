---
layout: default
title: Provisionnement
locale: fr
---

# Provisionnement TCC

Authagonal provisionne les utilisateurs dans les applications en aval selon le modèle **Try-Confirm-Cancel (TCC)**. Celui-ci garantit que toutes les applications donnent leur accord avant qu'un utilisateur obtienne l'accès, avec une annulation propre si l'une d'elles refuse.

## Quand le provisionnement s'exécute {#when-provisioning-runs}

Le provisionnement s'exécute automatiquement à chaque création d'utilisateur, quelle que soit la voie de création, sauf qu'un utilisateur invité est provisionné non pas à l'invitation, mais à sa première autorisation via un client doté de `ProvisioningApps` :

| Point de terminaison | Déclencheur |
|---|---|
| `POST /api/v1/profile/` | Création d'un utilisateur par un administrateur |
| `POST /api/auth/register` | Inscription en libre-service |
| SAML ACS (`POST /saml/{id}/acs`) | Première connexion SSO (nouvel utilisateur) |
| Callback OIDC (`GET /oidc/callback`) | Première connexion SSO (nouvel utilisateur) |
| SCIM (`POST /scim/v2/Users`) | Provisionnement par le fournisseur d'identité |
| `GET /connect/authorize` | Première autorisation via un client doté de `ProvisioningApps` |

Les combinaisons application/utilisateur déjà provisionnées sont ignorées (suivi dans la table `UserProvisions`). Une [admission dans une organisation](#organization-admission) par SCIM interroge à nouveau chaque application, et un `POST` limité à une organisation avec `active: false` crée le compte sans en interroger aucune.

Les voies de création d'utilisateur provisionnent dans **toutes les applications configurées**. Le point de terminaison d'autorisation ne provisionne que dans la liste `ProvisioningApps` du client.

**En cas de refus :** si une application de provisionnement refuse l'utilisateur lors de la phase Try, si un rappel échoue ou si la transaction échoue après les confirmations, chaque application susceptible de détenir quelque chose pour l'utilisateur est annulée ou compensée (voir [Échec et compensation](#failure-and-compensation)), et l'utilisateur nouvellement créé est annulé par un seul rollback que partagent les voies de création d'utilisateur (voir [Rollback d'un utilisateur créé](#rollback-of-a-created-user)). L'utilisateur se retrouve dans Authagonal et dans chaque application provisionnée, ou dans aucune. Cela évite les utilisateurs à moitié créés. Ce que voit l'appelant dépend de la voie :

| Voie | Réponse |
|---|---|
| Création par un administrateur (`POST /api/v1/profile/`), inscription en libre-service | `422 Unprocessable Entity` avec le motif du refus |
| SAML ACS, callback OIDC | `400 Bad Request`, `{ "error": "provisioning_rejected", "message": "..." }` |
| Création SCIM, jeton limité à un client | `400` SCIM, `scimType: invalidValue`, avec un message fixe (le texte de l'application en aval n'est pas renvoyé au fournisseur d'identité) |
| SCIM, limité à une organisation | Voir [Admission dans une organisation](#organization-admission) |
| Confirmation de la réclamation d'un compte sans mot de passe | `400 provisioning_rejected` en JSON, ou une redirection vers `/login?error=provisioning_rejected&error_description=...` pour un clic dans le navigateur (voir [Promouvoir un utilisateur](user-upgrade)) |
| `GET /connect/authorize` | Redirection vers le client avec `error=access_denied` |

La requête de création par un administrateur accepte `skipProvisioning: true`, destiné à un appelant first-party qui est lui-même la cible du provisionnement et ne souhaite pas que son propre rappel soit invoqué alors qu'il est en train de configurer l'utilisateur. Rien n'est alors provisionné et aucune application n'est appelée pour cet utilisateur.

## Configuration {#configuration}

### 1. Définir les applications de provisionnement
{: id="1-define-provisioning-apps"}

Dans `appsettings.json` :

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

`ReceiveGroups` est facultatif (`false` par défaut) : l'application reçoit aussi les [rappels de groupes](#group-callbacks).

`TryTimeoutSeconds` est facultatif (60 par défaut). Il s'applique en entier au Try d'une personne que SCIM ajoute à une organisation ou y réadmet, et à `/groups/try` ; tout autre Try (inscription, connexion, création par un administrateur) est abandonné au bout de 10 secondes au plus, quelle que soit la valeur. Augmentez-le lorsque l'application en aval effectue un vrai travail pendant ces deux-là. Confirm, Cancel et Deprovision utilisent toujours un délai d'expiration court et fixe (10 secondes), non réglable ; ces appels doivent toujours rester peu coûteux. Une valeur nulle ou négative définie dans la configuration empêche le démarrage de l'hôte, avec un message qui nomme le réglage.

La section de configuration `ProvisioningApps` n'est lue que si aucun `IProvisioningAppStore` n'est enregistré. Les fournisseurs Azure Table, AWS et SQL en enregistrent chacun un, et la bibliothèque résout alors les applications depuis ce stockage (voir [Résolution personnalisée des applications](#custom-app-resolution)) ; avec un fournisseur persistant, définissez donc les applications via l'API d'administration plutôt que dans `appsettings.json`.

### 2. Affecter des applications aux clients
{: id="2-assign-apps-to-clients"}

Chaque client déclare dans quelles applications ses utilisateurs doivent être provisionnés, via le champ `provisioningApps` de l'enregistrement du client. Définissez-le via l'API d'administration des clients (la configuration d'initialisation `Clients` ne porte pas ce champ). La création d'un client lie l'enregistrement complet, et `PUT /api/v1/clients/{clientId}` fusionne les champs envoyés avec le client stocké ; une requête qui ne porte que `provisioningApps` laisse donc le reste du client inchangé :

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

Lorsqu'un utilisateur donne son autorisation via `web-app`, il est provisionné dans `my-backend` s'il ne l'a pas déjà été.

## Protocole TCC {#tcc-protocol}

Authagonal effectue trois types d'appels HTTP vers votre point de terminaison de provisionnement. Tous utilisent `POST` avec un corps JSON et `Authorization: Bearer {ApiKey}`.

### Phase 1 : Try {#phase-1-try}

**Requête :** `POST {CallbackUrl}/try`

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

Les champs nuls (y compris `customAttributes` lorsque l'utilisateur n'en a pas) sont omis de la charge utile. `organizationId` est celui du compte ; il est omis tant que la personne est suspendue dans cette organisation ou en a été retirée.

**Réponses attendues :**

| Statut | Corps | Signification |
|---|---|---|
| `200` | `{ "approved": true }` | L'utilisateur peut être provisionné. L'application crée un enregistrement **en attente**. |
| `200` | `{ "approved": false, "reason": "..." }` | L'utilisateur est refusé. Aucun enregistrement n'est créé. |
| `2xx` | Corps vide | Traité comme une approbation. |
| `2xx` | Corps illisible | Traité comme une approbation, sauf lors d'une [admission dans une organisation](#organization-admission). |
| Hors 2xx | Quelconque | Traité comme un échec. |

Renvoyez une valeur `approved` explicite. Une réponse dont le corps ne peut pas être lu comme du JSON vaut approbation ; un point de terminaison mal configuré qui répond `200` avec une page HTML approuve donc tous les utilisateurs. Une [admission dans une organisation](#organization-admission) fait exception : là, c'est un échec.

Le `transactionId` identifie cette tentative de provisionnement. Votre application doit le conserver avec l'enregistrement en attente.

Une réponse d'approbation peut aussi renvoyer `organizationId`, `customAttributes` et `emailVerified`. Authagonal les fusionne dans l'utilisateur : `organizationId` n'est appliqué que si l'utilisateur n'en a pas déjà un (les applications suivantes dans la même transaction voient l'affectation précédente), les entrées de `customAttributes` sont fusionnées clé par clé, et `emailVerified: true` marque l'adresse e-mail de l'utilisateur comme confirmée (utilisez-le lorsque l'application en aval a déjà vérifié l'adresse ; l'inscription en libre-service omet alors l'e-mail de vérification). `organizationId` comme les attributs se retrouvent dans les jetons (revendication `org_id` ; attributs personnalisés via la configuration `UserClaims` des scopes). Les valeurs fusionnées sont enregistrées dans l'utilisateur une fois que toutes les applications ont confirmé. Lors d'une [admission dans une organisation](#organization-admission), `organizationId` est ignoré.

Elle peut aussi renvoyer `alreadyExists: true` (un booléen, `false` s'il est absent) pour indiquer que l'application détenait cet utilisateur avant cette transaction, comme c'est le cas d'un utilisateur repris par une migration, qui n'a pas d'enregistrement de provisionnement. Voir [Applications que l'utilisateur avait déjà](#apps-the-user-already-had).

### Phase 2 : Confirm {#phase-2-confirm}

Appelée uniquement si **toutes** les applications ont renvoyé `approved: true` lors de la phase Try.

**Requête :** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Réponse attendue :** `2xx` (corps quelconque). Votre application fait passer l'enregistrement en attente à l'état confirmé. Une réponse hors 2xx ou un délai dépassé (10 secondes) compte comme un échec de confirmation. Seul le statut est lu : la taille du corps n'a donc pas d'importance. Une réponse de succès signifie que votre application détient désormais le compte de l'utilisateur, quoi qu'elle ait répondu à `/try` : voir [Applications que l'utilisateur avait déjà](#apps-the-user-already-had).

### Phase 3 : Cancel {#phase-3-cancel}

Appelée lorsque la transaction échoue, afin de nettoyer ce qu'elle a laissé :

- Si le Try d'**une quelconque** application a été refusé, a échoué (une réponse de plus de 1 Mio compte comme un échec) ou a expiré, **chaque application déjà sollicitée par un Try reçoit un cancel** : les applications dont le Try a réussi, et aussi celle dont le Try a échoué, car elle a pu faire du travail avant que le refus ou l'échec n'atteigne Authagonal (un Try expiré en particulier a pu aboutir côté application).
- Si la confirmation d'une application échoue, l'application en échec et chaque application pas encore confirmée reçoivent un cancel (voir [En cas d'échec partiel de la confirmation](#on-partial-confirm-failure)).

Comme l'application en échec est elle aussi annulée, un cancel peut parvenir à une application qui ne détient aucun enregistrement pour le `transactionId` ; répondez-y quand même par `2xx`. Une application qui détenait déjà l'utilisateur peut recevoir un cancel après son confirm (voir [Applications que l'utilisateur avait déjà](#apps-the-user-already-had)).

**Requête :** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Réponse attendue :** `200` (corps quelconque). Votre application supprime l'enregistrement en attente.

Un cancel qui échoue est renvoyé aussitôt une fois ; si cela échoue aussi, Authagonal journalise l'erreur et poursuit : un cancel n'est plus jamais retenté ensuite, car l'expiration, côté votre application, des enregistrements non confirmés y pourvoit. Par sécurité, votre application doit **purger les enregistrements non confirmés au-delà d'une durée de vie** (par exemple 1 heure).

## Diagramme de flux {#flow-diagram}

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

### En cas d'échec {#on-failure}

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

### En cas d'échec partiel de la confirmation {#on-partial-confirm-failure}

Si une confirmation échoue, Authagonal annule l'ensemble de la transaction :

1. L'application en échec et chaque application qui n'a pas encore été confirmée reçoivent `POST {CallbackUrl}/cancel`.
2. L'application en échec, puis chaque application déjà confirmée **dans cette transaction** (la plus récente d'abord), font l'objet d'une compensation avec `DELETE {CallbackUrl}/users/{userId}` (le même appel que pour le [déprovisionnement](#deprovisioning)). On supprime aussi chez l'application en échec, car sa confirmation a pu aboutir avant que l'échec n'atteigne Authagonal (un délai dépassé, une connexion coupée au moment de la réponse), et cancel ne fait rien pour une application qui a dépassé sa confirmation. Les applications dans lesquelles l'utilisateur avait été provisionné par une transaction antérieure ne sont pas touchées (voir [Applications que l'utilisateur avait déjà](#apps-the-user-already-had)).
3. Une erreur de provisionnement est levée, et la voie appelante annule l'utilisateur nouvellement créé (ou, pour le point de terminaison d'autorisation, répond par une erreur).

Aucun enregistrement de provisionnement n'est écrit pour une transaction dont la confirmation a échoué ; une nouvelle tentative reprend donc toutes les applications.

La même compensation s'exécute lorsque quelque chose échoue après les confirmations : l'écriture des enregistrements de provisionnement, ou l'enregistrement des valeurs que les applications ont fusionnées dans l'utilisateur (`organizationId`, `customAttributes`, `emailVerified`). Chaque application confirmée dans cette transaction reçoit le `DELETE`, et les enregistrements de provisionnement que la transaction a écrits sont supprimés.

## Échec et compensation {#failure-and-compensation}

| Où cela échoue | Ce que fait Authagonal |
|---|---|
| Avant le premier Try (la liste des applications ou les enregistrements de provisionnement de l'utilisateur ne peuvent pas être lus, ou une application n'a pas de configuration) | Rien n'a été appelé, donc rien n'est annulé. Une erreur de provisionnement est levée et l'appelant annule. |
| Un Try est refusé, échoue ou expire | Chaque application déjà sollicitée par un Try, y compris celle en échec, reçoit `/cancel`. |
| Une confirmation échoue | L'application en échec et chaque application non confirmée reçoivent `/cancel` ; l'application en échec et chaque application confirmée avant elle reçoivent `DELETE`. |
| L'écriture des enregistrements de provisionnement ou l'enregistrement de la fusion échoue | Chaque application confirmée dans cette transaction reçoit `DELETE`. |
| Un `DELETE` de compensation n'est pas effectué | Il est renvoyé aussitôt une fois ; s'il n'est pas effectué non plus, il est **dû** (voir ci-dessous). |

Tout échec à l'intérieur du provisionnement, y compris une lecture du stockage avant le premier Try, parvient à l'appelant sous la forme d'une erreur de provisionnement, de sorte que le rollback de l'appelant s'exécute. La compensation s'exécute même si la requête qui l'a déclenchée a été abandonnée : un client qui raccroche ne peut pas laisser un compte d'application derrière lui.

### DELETE de compensation et suppressions dues {#compensating-deletes-and-owed-deletes}

Un `DELETE {CallbackUrl}/users/{userId}` de compensation est **effectué** lorsque l'application répond `2xx` ou `404` (elle ne détient aucun compte pour cet utilisateur, ce qui était le but de la suppression). Toute autre réponse, ou l'absence de réponse, ne compte pas comme effectué.

Un `DELETE` qui n'est pas effectué est renvoyé aussitôt. Si cela échoue aussi, il est enregistré comme **dû** : un enregistrement par utilisateur et par application, dans une table à part (`OwedCompensations`, dans Azure Table Storage, DynamoDB et SQL de la même façon) qui n'est jamais lue comme un enregistrement de provisionnement, de sorte qu'une suppression due n'est jamais prise pour le provisionnement de l'utilisateur dans cette application. L'enregistrement porte l'identifiant de transaction, le moment où la suppression est devenue due, le nombre de nouvelles tentatives et la dernière réponse de l'application.

Le service de nouvelle tentative des compensations dues renvoie ensuite le `DELETE` jusqu'à ce que l'application réponde `2xx` ou `404`, puis supprime l'enregistrement. Il :

- l'envoie une première fois une minute après qu'il est devenu dû, puis attend deux fois plus longtemps après chaque tentative échouée, jusqu'à une heure ; il reste à une heure et **n'abandonne jamais**, en journalisant chaque tentative et la réponse de l'application ;
- s'exécute uniquement sur le leader du cluster (un nœud autonome est toujours le leader) et lit la table des suppressions dues toutes les cinq minutes lorsque rien n'arrive à échéance plus tôt ;
- continue de réessayer pour une application qui n'est plus configurée, puisque la suppression reste due, tant que l'hôte a au moins une application configurée ;
- abandonne sans l'envoyer une suppression due lorsque l'utilisateur a, depuis, été de nouveau provisionné dans cette application (un enregistrement de provisionnement plus récent que la dette), car l'envoyer supprimerait le compte créé par la transaction suivante ;
- est enregistré par `AddAuthagonal`. Un hôte qui compose avec `AddAuthagonalCore` et enregistre ses propres stockages l'enregistre avec `AddHostedService<OwedCompensationRetrier>()` ; un hôte qui n'enregistre aucun `IOwedCompensationStore` ne peut rien devoir : le service s'arrête aussitôt, et une suppression compensatoire (DELETE) qui échoue deux fois est seulement journalisée au niveau Error puis abandonnée ; le compte de l'application reste en place et doit être supprimé à la main. Un tel hôte devrait enregistrer un `IOwedCompensationStore`.

Un hôte sans application de provisionnement configurée ne lit jamais la table `OwedCompensations` et ne voit rien de tout cela. Les suppressions encore dues depuis l'époque où il en avait une restent enregistrées et sont reprises dès qu'une application est configurée. `OwedCompensations` figure parmi les tables de [sauvegarde](backup-restore#default-tables) par défaut.

### Applications que l'utilisateur avait déjà {#apps-the-user-already-had}

Un reprovisionnement forcé (`ReprovisionAsync`) rejoue chaque application, même là où l'utilisateur a déjà un enregistrement de provisionnement. La compensation n'envoie jamais `DELETE` à une telle application, seulement `/cancel` : un reprovisionnement en échec ne doit pas retirer à l'utilisateur un compte d'application qu'il possède aujourd'hui. `/cancel` doit donc aussi annuler le `/confirm` de cette transaction. Il en va de même lorsqu'une autre transaction a enregistré l'utilisateur dans l'application pendant que celle-ci s'exécutait (la même requête envoyée deux fois) : l'application reçoit `/cancel` et l'enregistrement reste.

Sinon, Authagonal ne connaît un compte que par son enregistrement de provisionnement. Une application qui détenait l'utilisateur sans cet enregistrement, par exemple une application dont les personnes ont été reprises avec l'[outil de migration](migration), le signale en répondant à `/try` avec `alreadyExists: true`. Pour cette transaction, l'application est traitée comme une application que l'utilisateur avait déjà : elle reçoit `/cancel` et jamais `DELETE`, ni immédiatement ni en suppression due. L'enregistrement de provisionnement est toujours écrit lorsque la transaction réussit et supprimé lorsqu'elle échoue.

Une telle application doit toujours le compte au moment de `/confirm`. Une réponse de succès à `/confirm` signifie que l'application détient désormais le compte de l'utilisateur, quoi qu'elle ait répondu à `/try` : entre les deux, une autre connexion de la même personne a pu échouer et faire supprimer le compte. Une application qui constate qu'il a disparu le recrée, ou répond à `/confirm` par une erreur, qui fait échouer la transaction, de sorte que la connexion suivante redemande.

### Rollback d'un utilisateur créé {#rollback-of-a-created-user}

Les voies qui créent un utilisateur puis le provisionnent l'annulent par **un seul rollback partagé** lorsque le provisionnement échoue :

| Appelant | Réponse |
|---|---|
| Inscription en libre-service (`POST /api/auth/register`) | `422`, `provisioning_rejected` |
| Création par un administrateur (`POST /api/v1/profile/`) | `422`, `provisioning_rejected` |
| SAML ACS | `400`, `provisioning_rejected` |
| Rappel OIDC | `400`, `provisioning_rejected` |
| Création par SCIM (`POST /scim/v2/Users`), jeton limité à un client | SCIM `400`, `scimType: invalidValue` |
| SCIM, limité à une organisation | Voir [Admission dans une organisation](#organization-admission) |

Le rollback supprime, dans cet ordre, tout ce que la création a produit pour cet utilisateur : les enregistrements de provisionnement de l'utilisateur, l'entrée de l'index d'identifiant externe SCIM posée par la création (seule une création par SCIM en pose une), puis l'utilisateur. Une requête renvoyée ensuite ne trouve rien de la première et aboutit. Chaque suppression s'exécute séparément, jamais avec le jeton d'annulation de la requête, de sorte qu'un client qui raccroche ne peut pas laisser l'utilisateur à moitié supprimé. Si une suppression échoue, les autres ne s'arrêtent pas ; une fois toutes tentées, les échecs sont levés ensemble, de sorte qu'un appelant ne signale jamais un rollback qui n'a pas eu lieu (la réponse du tableau n'est alors pas envoyée). Les suppressions dues ne font pas partie du rollback : elles décrivent des suppressions encore à faire auprès des applications en aval et survivent à l'utilisateur.

Chaque appelant garde sa propre réponse, comme dans le tableau ; seule la suppression est partagée.

## Admission dans une organisation {#organization-admission}

Lorsque l'[annuaire](scim#organization-scoped-scim) d'une organisation fait de quelqu'un un membre `active`, ou ouvre son compte fermé, chaque application de provisionnement est d'abord interrogée. Les changements de nom, de rôles ou de groupes, la désactivation et `DELETE` n'interrogent pas.

C'est une transaction comme les autres, avec ces différences :

- Chaque application configurée est interrogée, y compris celles qui détiennent déjà la personne.
- Dans `/try`, `organizationId` est l'organisation que l'on rejoint, quelle que soit celle du compte.
- **Approuvez un `/try` pour quelqu'un que vous comptez déjà dans cette organisation, sans prendre une deuxième place.**
- **`/cancel` doit annuler le `/confirm` de cette transaction aussi bien que son `/try`.** Une application qui détenait déjà la personne ne reçoit jamais de `DELETE` (voir [Applications que l'utilisateur avait déjà](#apps-the-user-already-had)).
- Une réponse `2xx` dont le corps ne peut pas être lu est un échec, pas une approbation. Un corps vide vaut approbation.
- `organizationId` dans la réponse est ignoré. `customAttributes` et `emailVerified` sont fusionnés, puis retirés si l'admission échoue.
- L'appartenance est écrite après que toutes les applications ont confirmé. Si cette écriture échoue, les applications sont compensées comme après un échec du confirm.

| Résultat | Réponse SCIM |
|---|---|
| Une application répond `"approved": false` | `400 invalidValue`, avec le `reason` de l'application |
| Tout autre échec | `503` ; la requête peut être renvoyée |

Dans les deux cas, personne n'est admis, et un compte créé pour la requête est supprimé.

**Votre propre orchestrateur.** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` a une implémentation par défaut qui exécute `ReprovisionAsync` puis `commit`. Une implémentation existante compile toujours, mais ses applications ne sont pas informées de l'organisation et gardent leur place quand `commit` échoue. Redéfinissez-la si une application compte des places. N'exécutez `commit` qu'après l'accord de toutes les applications. Pour un `400` avec le motif de l'application, levez une `ProvisioningException` avec `Refused = true` ; tout autre échec donne un `503`.

## Rappels de groupes {#group-callbacks}

Une application avec `ReceiveGroups` est interrogée sur chaque modification qu'un annuaire apporte aux [groupes SCIM](scim#groups) d'une organisation, et peut la refuser. Les groupes des jetons limités à un client ne sont pas envoyés. Les appels sont `POST {CallbackUrl}/groups/try`, puis `/groups/confirm` ou `/groups/cancel`, avec `Authorization: Bearer {ApiKey}`.

Un outil de conception qui donne à chaque membre de `Design team` une place dans un ensemble de licences reçoit ceci sur `/groups/try` :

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

`change` vaut `upsert` ou `delete`. `externalId` est omis quand le groupe n'en a pas. Une suppression liste les membres du groupe dans `removeMembers`. `/groups/confirm` a le même corps, avec les membres tels qu'ils ont été écrits. `/groups/cancel` a :

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

Réponses à `/groups/try` :

| Statut | Corps | Signification |
|---|---|---|
| `2xx` | Vide, ou `{ "approved": true }` | Accepté. |
| `2xx` | `{ "approved": false, "reason": "..." }` | La modification est refusée. |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | Accepté, sauf pour ces personnes. |
| `2xx` | Un corps qui ne peut pas être lu | Échec. |
| Hors 2xx | Quelconque | Échec. |

- L'ordre est : le `/groups/try` de chaque application, puis le groupe est écrit, puis le `/groups/confirm` de chaque application.
- Un refus donne `400 invalidValue` à l'annuaire, avec le `reason`. Les applications qui avaient accepté reçoivent `/groups/cancel`.
- `refusedMembers` ne compte que pour les personnes de `addMembers` ou de `removeMembers`. Avec `PATCH`, le reste de la modification est effectué et la réponse est ensuite `400`. Avec `POST`, `PUT` et `DELETE`, la modification entière est refusée.
- En cas d'échec, le groupe reste tel qu'il était et la réponse est `503` ; l'annuaire renvoie la requête. `/groups/cancel` doit annuler le `/groups/try` ou le `/groups/confirm` de cette transaction.
- Si le groupe change pendant que les applications sont interrogées, au point que la modification dépasse ce qu'elles ont approuvé, elles le sont à nouveau avec un nouveau `transactionId`. Après trois tours, la réponse est `503`.
- `/groups/try` attend pendant `TryTimeoutSeconds` ; confirm et cancel attendent 10 secondes. Un cancel en échec est envoyé une fois de plus : faites donc expirer vous-même les enregistrements non confirmés.

Une personne qui quitte l'organisation ou qui est suspendue n'est pas envoyée ici. Les [événements d'organisation](organizations#organization-events) `organization.member.removed` et `organization.member.suspended` sont le seul avis.

## Résolution personnalisée des applications {#custom-app-resolution}

La bibliothèque choisit pour vous la source des applications :

- Lorsqu'un `IProvisioningAppStore` est enregistré, ce que font tous les fournisseurs Azure Table, AWS et SQL, les applications proviennent du stockage (`StoreProvisioningAppProvider`) et sont gérées via l'API d'administration décrite ci-dessous.
- Sinon, elles sont lues depuis la section de configuration `ProvisioningApps` (`ConfigProvisioningAppProvider`).

Enregistrez votre propre `IProvisioningAppProvider` avant `AddAuthagonal` pour résoudre les applications autrement, par exemple par locataire ; l'implémentation par défaut de la bibliothèque n'est ajoutée que si aucune n'est enregistrée :

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

Le fournisseur renvoie une liste d'applications et leurs URL de rappel. Le `TccProvisioningOrchestrator` appelle Try/Confirm/Cancel sur chacune.

> **Par défaut, `CallbackUrl` doit être routable publiquement.** Authagonal la valide lors de son écriture, puis à nouveau à chaque requête qu'il émet, en refusant les cibles loopback, RFC1918, link-local et `.internal`/`.local` (un rappel de provisionnement est une URL que le serveur va chercher). Une application de provisionnement exécutée au sein de votre propre réseau est un déploiement pris en charge : nommez-la dans [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard).

### API d'administration {#admin-api}

Les applications conservées dans le stockage se gèrent sur `/api/v1/provisioning/apps` (politique `IdentityAdmin` ; chaque modification est auditée) :

| Route | Comportement |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`. La clé d'API n'est jamais renvoyée, seulement `hasApiKey`. `limit` est le quota d'applications, nul en l'absence de quota. |
| `POST /` | Création. `name` et `callbackUrl` sont obligatoires ; `apiKey`, `tryTimeoutSeconds` et `receiveGroups` (par défaut `false`) sont facultatifs. Un `appId` de 12 caractères est généré. Au-delà du quota, `400 provisioning_app_limit`. |
| `PUT /{appId}` | Remplace `name`, `callbackUrl` et `tryTimeoutSeconds` (`name` et `callbackUrl` sont de nouveau obligatoires). Un `apiKey` omis ou nul laisse la clé inchangée ; une chaîne vide l'efface. Un `receiveGroups` omis reste inchangé. `404 app_not_found` pour une application inconnue. |
| `DELETE /{appId}` | `{ "removed": true }`. |
| `POST /{appId}/test` | Envoie à l'application un Try avec un utilisateur de test fixe (`test-user`, `test@example.com`), avec un délai d'expiration de 10 secondes. Renvoie `{ "success", "statusCode", "body" }` (corps tronqué à 1000 caractères). Les échecs de connexion renvoient `success: false, statusCode: 0` plutôt qu'un statut d'erreur. |

`callbackUrl` doit être une URL `http` ou `https` absolue pointant vers un hôte externe, comme décrit ci-dessus. `tryTimeoutSeconds` est borné entre 5 et 300 secondes. L'`appId` est la valeur qu'un client liste dans `provisioningApps`.

## Déprovisionnement {#deprovisioning}

Lorsqu'un utilisateur est supprimé via l'API d'administration (`DELETE /api/v1/profile/{userId}`) ou déprovisionné via SCIM par un jeton limité à un client (`DELETE /scim/v2/Users/{id}`, une suppression logique qui désactive l'utilisateur), Authagonal appelle `DELETE {CallbackUrl}/users/{userId}` sur chaque application dans laquelle l'utilisateur avait été provisionné, avec un délai d'expiration de 10 secondes, et supprime l'enregistrement de provisionnement. Cette opération est exécutée au mieux : les échecs sont journalisés mais ne bloquent pas la suppression. Une application qui n'est plus configurée est ignorée avec un avertissement.

Un `DELETE` SCIM [limité à une organisation](scim#organization-scoped-scim) n'appelle aucune application : il met fin à une appartenance, et l'événement d'organisation `organization.member.removed` le signale.

`ReprovisionAsync` sur `IProvisioningOrchestrator` relance Try et Confirm pour chaque application, même lorsque l'utilisateur y est déjà provisionné. La bibliothèque l'utilise lorsqu'un compte sans mot de passe est réclamé (voir [Promouvoir un utilisateur](user-upgrade)) ; une simple reconnexion ne le fait jamais.

## Implémenter les points de terminaison en amont {#implementing-the-upstream-endpoints}

### Exemple minimal (Node.js/Express) {#minimal-example-nodejsexpress}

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

---
layout: default
title: Provisionnement SCIM 2.0
locale: fr
nav_order: 13
---

# Provisionnement SCIM 2.0

Authagonal prend en charge SCIM 2.0 (System for Cross-domain Identity Management) pour le provisionnement automatisé des utilisateurs depuis des fournisseurs d'identité d'entreprise tels que Microsoft Entra ID, Okta et OneLogin.

## Vue d'ensemble {#overview}

SCIM est un protocole de provisionnement entrant : votre fournisseur d'identité envoie les modifications d'utilisateurs et de groupes à Authagonal. Il complète le provisionnement sortant TCC (Try-Confirm-Cancel) existant, qui envoie les utilisateurs vers les applications en aval.

**Opérations prises en charge :**
- CRUD des utilisateurs (création, lecture, modification et suppression : désactivation logicielle, ou retrait de l'organisation en [portée organisation](#organization-scoped-scim))
- CRUD des groupes avec gestion des membres
- Filtrage (opérateurs `eq` et `co` sur `userName`, `externalId`, `displayName`)
- Pagination : par curseur (`cursor`/`nextCursor`) sur les utilisateurs comme sur les groupes ; `startIndex` reste accepté sur les groupes, et sur les utilisateurs limités à une organisation, mais n'est pas annoncé
- PATCH pour les modifications partielles (y compris la désactivation par `active=false`)
- Correspondance groupe-rôle résolue à l'émission des jetons

**Non pris en charge :** opérations en masse, tri, ETags, gestion des mots de passe via SCIM.

Un jeton est limité à son client SCIM : un utilisateur ou un groupe créé par un client est invisible (404) pour tout autre. Un identifiant [limité à une organisation](#organization-scoped-scim) est, lui, limité à une seule organisation.

## Générer un jeton SCIM {#generating-a-scim-token}

Les endpoints SCIM sont authentifiés par des Bearer tokens statiques, ou par le jeton d'un [émetteur externe](#external-issuers). Générez les jetons via l'API d'administration :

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

La réponse contient le jeton brut **une seule fois**. Il est stocké sous forme de hachage SHA-256 et ne peut pas être récupéré par la suite : conservez-le donc en lieu sûr.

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

Omettez `expiresInDays` (ou passez `0`) pour un jeton sans expiration.

### Associer une organisation aux utilisateurs d'un connecteur {#tagging-a-connectors-users-with-an-organization}

`organizationId` est optionnel. Lorsqu'il est défini, chaque utilisateur provisionné via ce jeton est enregistré avec cet
`OrganizationId`, qui est émis sous forme de revendication `org_id` dans ses jetons. SCIM ne permet pas à un connecteur
d'indiquer lequel de vos clients finaux il synchronise : le cœur de SCIM ne définit aucun attribut d'organisation, et
l'extension entreprise n'est pas implémentée (voir *Prise en charge des schémas* ci-dessous). Lier cette valeur à l'identifiant
répond à la question sans avoir besoin d'un client OAuth pour chacun de vos clients finaux.

Si vous l'omettez, les utilisateurs ne sont associés à aucune organisation, ce qui était le comportement de tous les jetons avant l'apparition de ce champ. Rien n'est jamais
déduit de l'identifiant du client.

Deux règles :

- **À la création seulement.** Une synchronisation ultérieure via un jeton associé à une autre organisation ne réassocie pas un compte existant.
- **Elle précède le provisionnement.** Une réponse TCC `/try` ne renseigne qu'une organisation encore vide
  (voir [Provisionnement](provisioning.md)) : une liaison explicite à l'identifiant l'emporte donc, et le contenu de `/try`
  transporte la valeur liée afin qu'une application en aval puisse voir de quel client final provient la synchronisation.

Lorsque `organizationId` désigne une [organisation](organizations) existante, la création écrit aussi une appartenance `active` à celle-ci (sans rôle) et journalise `scim.organization_member_added` dans l'audit : l'utilisateur ne se voit donc pas ensuite refuser un jeton par le contrôle d'appartenance de l'organisation. Un identifiant qui ne désigne aucune organisation reste une simple étiquette `org_id`, ce que produisent les jetons émis avant l'existence des organisations. Comme l'étiquette, l'appartenance n'est écrite qu'à la création.

> **Étiqueter n'est pas isoler.** La propriété est appliquée par **client**, et non par jeton. Deux jetons émis
> pour le même client constituent une seule identité dotée de deux secrets, et chacun peut lire, renommer, désactiver et
> supprimer ce que l'autre a créé. Cela ne pose pas de problème lorsqu'une seule partie les détient tous. Si des
> connecteurs qui ne se font pas mutuellement confiance détiennent chacun le leur, attribuez un client à chacun et gardez des jetons limités au client.
> Les jetons [limités à une organisation](#organization-scoped-scim) n'isolent les connecteurs que s'ils appartiennent à des
> organisations différentes : deux jetons d'une même organisation partagent tous les membres et tous les groupes, quel que soit le client pour lequel chacun est émis.

### Limiter les identités qu'un connecteur peut créer {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` est le seul moyen de contrôler **quels** utilisateurs un identifiant SCIM peut provisionner. Définissez-le.

L'omettre produit un jeton sans restriction, et « sans restriction » va plus loin qu'il n'y paraît. Un utilisateur que crée un jeton limité à un client est
enregistré avec `EmailConfirmed = true` (l'adresse est considérée comme prouvée dès cet instant) : un connecteur
sans restriction peut donc créer `ceo@some-other-company.example` sous forme de compte pré-vérifié. Lorsque le véritable
propriétaire se connecte plus tard par fédération, un enregistrement sans connexion externe existante est adopté au lieu
d'être refusé, si bien que sa connexion se lie à ce compte ; et comme `ScimProvisionedByClientId` désigne toujours le
connecteur qui l'a créé, ce connecteur conserve l'entière propriété de l'objet : il peut lire le profil, renommer
le `userName`, le désactiver (ce qui révoque tous les octrois), ou le supprimer, ce qui purge les passkeys et les
appartenances aux groupes de l'utilisateur et marque la ligne comme supprimée (tombstone), de sorte que le connecteur légitime pour ce domaine reçoit un 404 sur chaque
opération.

Un jeton qui omet ce champ journalise un avertissement à sa création, en indiquant l'identifiant du jeton.

Fournissez des domaines nus (`acme.example`, et non `@acme.example`, ni une adresse). Une valeur qui ne pourrait jamais correspondre est
refusée plutôt qu'enregistrée, car une limite qui n'autorise rien est indiscernable d'un connecteur mal configuré.

Les opérateurs peuvent aussi définir une limite dans la configuration :

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

Les deux sont **intersectées**, et une liste vide, quelle qu'en soit la source, signifie « aucune limite de cette source ». Ainsi, deux
listes vides donnent un jeton sans restriction ; l'une ou l'autre seule s'applique telle quelle ; et lorsque les deux sont définies, seuls les domaines présents dans les deux sont
autorisés : la création d'un jeton peut restreindre la limite configurée par un opérateur, mais jamais l'élargir.
Si les deux sont définies et n'ont aucun domaine en commun, le jeton n'autorise aucune adresse, et la création d'un tel jeton est refusée
avec `400 invalid_request`. (Après une modification de la limite configurée, un jeton créé auparavant n'est refusé pour toute adresse que s'il a sa propre limite et que celle-ci ne partage aucun domaine avec la nouvelle ; sinon il continue de fonctionner, pour les domaines autorisés par les deux limites ou, si une seule des deux est définie, pour celle-ci.)

La limite est appliquée à la création comme lors d'un `PUT` ou d'un `PATCH`, si bien qu'un renommage ne peut pas faire passer un compte dans un domaine que l'identifiant
n'est pas autorisé à provisionner.

### Lister les jetons {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### Révoquer un jeton {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## Configurer votre fournisseur d'identité {#configuring-your-identity-provider}

### URL du locataire {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### Authentification {#authentication}

Utilisez **OAuth Bearer Token** avec le jeton généré ci-dessus, ou acceptez le jeton du fournisseur d'identité lui-même ([Émetteurs externes](#external-issuers)).

### Microsoft Entra ID {#microsoft-entra-id}

1. Dans le portail Azure, allez dans **Enterprise Applications** > votre application > **Provisioning**
2. Réglez Provisioning Mode sur **Automatic**
3. Saisissez le Tenant URL : `https://your-instance/scim/v2`
4. Saisissez le Secret Token : le jeton brut obtenu à l'étape de génération
5. Cliquez sur **Test Connection** pour vérifier
6. Configurez les correspondances d'attributs (voir ci-dessous)

### Okta {#okta}

1. Dans la console d'administration Okta, allez dans **Applications** > votre application > **Provisioning**
2. Activez **SCIM connector**
3. Définissez la Base URL : `https://your-instance/scim/v2`
4. Réglez Authentication Mode sur **HTTP Header**
5. Saisissez le Bearer token

### OneLogin {#onelogin}

1. Dans l'administration OneLogin, allez dans **Applications** > votre application > **Provisioning**
2. Activez le provisionnement
3. Définissez la SCIM Base URL : `https://your-instance/scim/v2`
4. Définissez le SCIM Bearer Token

## Endpoints SCIM {#scim-endpoints}

| Méthode | Chemin | Description |
|--------|------|-------------|
| GET | `/scim/v2/Users` | Lister / filtrer les utilisateurs |
| GET | `/scim/v2/Users/{id}` | Obtenir un utilisateur |
| POST | `/scim/v2/Users` | Créer un utilisateur |
| PUT | `/scim/v2/Users/{id}` | Remplacer un utilisateur |
| PATCH | `/scim/v2/Users/{id}` | Modification partielle |
| DELETE | `/scim/v2/Users/{id}` | Marquer comme supprimé (désactive ; un GET ultérieur renvoie 404). En portée organisation, retire le membre |
| GET | `/scim/v2/Groups` | Lister / filtrer les groupes |
| GET | `/scim/v2/Groups/{id}` | Obtenir un groupe |
| POST | `/scim/v2/Groups` | Créer un groupe |
| PUT | `/scim/v2/Groups/{id}` | Remplacer un groupe |
| PATCH | `/scim/v2/Groups/{id}` | Ajouter / retirer des membres |
| DELETE | `/scim/v2/Groups/{id}` | Supprimer un groupe |
| GET | `/scim/v2/ServiceProviderConfig` | Capacités |
| GET | `/scim/v2/Schemas` | Définitions des schémas |
| GET | `/scim/v2/ResourceTypes` | Types de ressources |

Chaque endpoint est aussi exposé sans le segment `/v2` (par exemple `/scim/Users`) pour les fournisseurs d'identité qui ajoutent leur propre chemin. Les endpoints de découverte (`ServiceProviderConfig`, `Schemas`, `ResourceTypes`, ainsi que les URL de base nues `/scim/` et `/scim/v2/`, qui renvoient le ServiceProviderConfig) sont anonymes ; tout le reste exige un Bearer token SCIM.

Les endpoints d'utilisateurs et de groupes sont limités à 200 requêtes par minute et par client SCIM, ou par organisation en portée organisation ; les requêtes excédentaires reçoivent une erreur SCIM de statut `429`.

## Correspondance des attributs {#attribute-mapping}

### Attributs d'utilisateur {#user-attributes}

| Attribut SCIM | Champ Authagonal |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (à défaut, `locale`) | `Locale` |

### Attributs de groupe {#group-attributes}

| Attribut SCIM | Champ Authagonal |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### Prise en charge des schémas {#schema-support}

Uniquement les ressources `User` et `Group` du cœur de SCIM 2.0 (RFC 7643). Les tableaux ci-dessus constituent l'ensemble complet pris en charge.

L'**extension entreprise pour les utilisateurs n'est pas implémentée** : `employeeNumber`, `costCenter`, `organization`,
`division`, `department` et `manager` sont donc acceptés puis ignorés plutôt qu'enregistrés, à la création, au remplacement comme au
PATCH. Entra et Okta en mappent plusieurs dans leurs correspondances d'attributs par défaut : un connecteur standard
n'a donc pas besoin qu'on les retire. (Avant la version 0.27.0, un PATCH qui en contenait un était rejeté EN BLOC avec
`400 invalidPath`, ce qui faisait échouer chaque synchronisation incrémentale alors que les créations réussissaient, et pouvait bloquer un
déprovisionnement `active: false` à cause d'un attribut sans rapport.)

Cet assouplissement est étroit : un chemin du CŒUR mal orthographié, comme `name.givenNam`, répond toujours `400` à un jeton limité au client, et
les attributs en lecture seule (`id`, `meta`, `groups`) conservent leur refus au titre de `mutability`.

Une opération PATCH sans `path` applique tous les attributs ci-dessus que nomme son `value`, y compris `emails` (quand aucun `userName` n'est fourni), `displayName` (quand ni `name.givenName` ni `name.familyName` n'est fourni) et les noms écrits sous la forme `name.givenName`. Un attribut d'une telle valeur que le serveur ne connaît pas, y compris un attribut mal orthographié, est ignoré : le reste de la valeur est appliqué et la réponse est `200`. Un attribut du cœur mal orthographié ou inconnu nommé dans un `path` reçoit en revanche la réponse `400 invalidPath`, sauf sur un utilisateur sous un jeton limité à une organisation, qui l'ignore là aussi. Dans un `add` sans `path`, une entrée `emails` ne change l'adresse du compte que si elle est principale, de type `work` ou sans type ; une autre adresse la laisse telle quelle. Une valeur `emails` qui ne désigne aucune adresse (une chaîne ou un tableau vide, ou des entrées dont le `value` est absent, `null` ou vide) laisse l'adresse telle quelle, et le reste de l'opération est appliqué. Un attribut de type chaîne (`userName`, `externalId`, les parties du nom, `displayName`, `preferredLanguage`, `locale`) dont la valeur n'est pas une chaîne, un `emails` qui n'est ni une chaîne ni un tableau, une entrée `emails` qui n'est pas un objet, et une entrée `emails` dont le `value` est d'un autre type sont refusés avec 400 `invalidValue`, avec ou sans `path`. Le cas de `null` est différent : pour `emails` ou un attribut de type chaîne, il est ignoré dans une opération sans `path`, et refusé avec 400 quand un `path` nomme l'attribut. `active` à `null` est refusé avec 400 dans les deux cas. Les `members` d'un groupe ne sont modifiés que par une opération dont le `path` les nomme, et là, une entrée qui n'est pas un objet est refusée avec 400 `invalidValue`.

Notez que l'attribut entreprise `organization` ne devient **pas** l'`org_id` de l'utilisateur. Cette valeur est
affirmée par le propre fournisseur d'identité du client, alors que la liaison à l'identifiant décrite ci-dessus est définie par
l'opérateur ; utilisez plutôt `organizationId` sur le jeton.

## Détails du comportement {#behavior-details}

La création et la désactivation d'utilisateurs décrites ici sont celles d'un jeton limité à un client. Pour l'autre type, voir [SCIM limité à une organisation](#organization-scoped-scim).

### Création d'utilisateur {#user-creation}
- Les utilisateurs provisionnés par SCIM sont créés avec `EmailConfirmed = true` (SSO uniquement, sans mot de passe).
- Le champ `ScimProvisionedByClientId` enregistre quel client SCIM a créé l'utilisateur.
- Si le client a des `ProvisioningApps` configurées, le provisionnement TCC est déclenché automatiquement. Si le provisionnement rejette l'utilisateur, la création SCIM est annulée et la réponse est un `400` SCIM avec `scimType: invalidValue` et un message fixe (le texte propre à l'application en aval n'est délibérément pas renvoyé au client SCIM).
- Créer un utilisateur dont le `userName` ou l'`externalId` existe déjà renvoie un conflit SCIM `409`. Les changements d'adresse e-mail via PUT ou PATCH font l'objet du même contrôle de conflit. Une adresse changée doit en outre être [prouvée](#a-change-of-address) avant que le compte s'ouvre de nouveau.
- L'index des `externalId` est écrit après le compte. Une requête interrompue entre les deux est menée à terme en la renvoyant : un `PUT` ou un `PATCH` comme d'habitude, et un `POST` même s'il répond toujours `409` sur le `userName`. Si un autre compte prend l'`externalId` entre la vérification et cette écriture, la réponse est `409` et le compte est remis dans son état antérieur, avant toute révocation de grant, tout appel de hook ou toute entrée d'audit. Une requête qui ne change pas l'`externalId` n'est pas refusée à cause de lui : si sa ligne d'index a été perdue et qu'un autre compte la prend à ce moment-là, la requête est exécutée et l'index reste à l'autre compte. Un `PUT` ou `PATCH` qui laisse le compte désactivé révoque ses grants, même s'il l'était déjà. Un `GET` filtré par `externalId eq` ne répond que là où cet index et le compte concordent. Si autre chose que SCIM a modifié l'`externalId` du compte (une nouvelle exécution de la migration, par exemple), il ne trouve rien, ni pour l'ancienne valeur ni pour la nouvelle, jusqu'à ce qu'un `PUT` envoyant la nouvelle valeur, ou n'importe quel `PATCH`, écrive l'index.

### Désactivation d'utilisateur {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` **marque la ressource comme supprimée** (tombstone) : il désactive l'utilisateur, conserve l'enregistrement local et renseigne `ScimDeletedAt`. Un `GET /scim/v2/Users/{id}` ultérieur renvoie **404**, comme l'exige le §3.6 de la RFC 7644 (« the service provider MUST return a 404 for all operations associated with the previously deleted resource »). Ne confirmez pas un déprovisionnement en relisant la ressource et en vous attendant à `active: false`. La lecture renvoie un 404, et c'est le signe d'un succès.
- L'enregistrement est conservé plutôt qu'effacé afin qu'une personne réembauchée puisse être recréée : le marqueur de suppression libère le `userName`/`externalId` dont une nouvelle ressource a besoin, tandis que le compte local, son historique d'audit et ses appartenances aux groupes subsistent.
- Un `PATCH` avec `active = false` désactive aussi l'utilisateur.
- Les utilisateurs désactivés ne peuvent pas se connecter par mot de passe, SAML ou OIDC.
- Tous les octrois (jetons de rafraîchissement, sessions) sont révoqués lors de la désactivation.
- Le déprovisionnement des applications en aval n'est déclenché que par `DELETE` ; une désactivation par `PATCH` révoque les octrois mais laisse les applications en aval intactes.
- La suppression du compte lui-même (API d'administration, purge) retire les lignes de l'index `externalId` qui lui sont liées, de sorte que l'`externalId` peut être réutilisé.

### Filtrage {#filtering}
La grammaire complète des filtres du §3.4.2.2 de la RFC 7644 est prise en charge.

**Opérateurs :** `eq`, `ne`, `co`, `sw`, `ew`, `gt`, `ge`, `lt`, `le` et `pr` (présence).
**Opérateurs logiques :** `and`, `or`, `not (...)`, avec regroupement par parenthèses. `and` est prioritaire sur `or`.
**Chemins :** sous-attributs (`name.givenName`), attributs multivalués (`emails.value`), chemins de valeur (`emails[type eq "work"].value`) et noms préfixés par une URN (`urn:ietf:params:scim:schemas:core:2.0:User:userName`).

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

La sémantique suit la RFC : la comparaison de chaînes ne tient pas compte de la casse, un attribut multivalué correspond lorsque l'un quelconque de ses éléments correspond, et un attribut absent rend toute comparaison fausse, sauf `ne`. Une entrée qui n'est pas un filtre SCIM valide est rejetée avec `400` et `scimType: invalidFilter`, avec un message qui nomme le problème.

**Performances.** `userName eq` et `externalId eq` (les recherches qu'Entra et Okta effectuent avant chaque création ou modification) sont résolus par des lectures ponctuelles indexées plutôt que par un parcours de liste : ils restent donc rapides quel que soit le nombre d'utilisateurs. Tout autre filtre est évalué au fil de la pagination des utilisateurs du client, de façon bornée : les données personnelles des utilisateurs sont chiffrées au repos et ne sont interrogeables que via des index aveugles, si bien que des prédicats plus riches ne peuvent pas être délégués au stockage. En pagination par curseur, `totalResults` est **omis** tant que `nextCursor` est présent, et donne le total exact une fois `nextCursor` absent. Voir Pagination.

### Pagination {#pagination}
Les listes d'utilisateurs utilisent la **pagination par curseur**. Chaque page de `GET /scim/v2/Users` renvoie une propriété `nextCursor` dans la réponse de liste ; renvoyez-la sous la forme `?cursor=` pour obtenir la page suivante. Lorsque `nextCursor` est absent, la liste est complète. La taille de page est contrôlée par `count` (100 par défaut, 200 au maximum).

Pour un jeton limité à un client, demander un `startIndex` supérieur à 1 sur l'endpoint Users renvoie une erreur `400` qui vous oriente vers la pagination par curseur ; la pagination par décalage au-delà de la première page n'est pas proposée. `totalResults` est **entièrement omis** tant que `nextCursor` est présent, et ne porte le total exact que sur la dernière page. Il n'indique délibérément pas la taille de la page renvoyée : un client de synchronisation qui lisait `totalResults`, constatait qu'il était égal au nombre de ressources qu'il venait de recevoir et en concluait qu'il détenait tout l'annuaire, lisait en réalité le locataire de façon incomplète sans s'en apercevoir. Pilotez la boucle avec `nextCursor`, jamais avec `totalResults`, et considérez un `totalResults` absent comme « pas encore connu », et non comme zéro.

**Les listes de groupes sont aussi paginées par curseur.** `GET /scim/v2/Groups` renvoie un `nextCursor` dans sa forme filtrée
comme non filtrée ; suivez-le de la même façon. `startIndex` reste accepté sur Groups pour les clients qui l'utilisent
déjà, mais il n'est **pas annoncé** dans `ServiceProviderConfig` et il ne faut pas s'y fier : `pagination.index` est une
affirmation sur le fournisseur, et non sur une collection, et `/Users` ne le prend pas en charge ; la seule valeur
vraie partout est donc `false`. Utilisez les curseurs, qui fonctionnent sur les deux.

Une liste de groupes filtrée parcourt le contenu par fenêtres bornées plutôt que de charger tout le locataire : elle peut donc renvoyer
une page vide alors que des correspondances existent plus loin. Dans ce cas, elle renvoie un `nextCursor` et **omet**
`totalResults` : une page vide avec un curseur signifie « continuez », et une page vide sans curseur signifie que l'ensemble
filtré est réellement vide. Ne traitez pas la première page vide comme la fin de la collection.

`count=0` renvoie `totalResults` sans aucune ressource (§3.4.2.4 de la RFC 7644) sur les deux collections, et un `count`
négatif est refusé avec un `400` plutôt que ramené à une valeur admise.

### Appartenance aux groupes via PATCH {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` accepte les formes d'appartenance qu'envoient réellement les principaux fournisseurs d'identité :

- **Ajouter des membres :** `op: "add"` avec `path: "members"` et un tableau de valeurs composé d'objets `{ "value": "user-id" }`. Les doublons sont ignorés.
- **Remplacer les membres :** `op: "replace"` avec `path: "members"` remplace l'ensemble des membres par le tableau fourni.
- **Retirer un membre précis (tableau de valeurs) :** `op: "remove"` avec `path: "members"` et un tableau de valeurs contenant les identifiants des membres à retirer (la forme qu'envoie Entra ID).
- **Retirer un membre précis (filtre de chemin) :** `op: "remove"` avec `path: 'members[value eq "user-id"]'`, l'identifiant étant porté par le filtre de chemin, sans valeur (la forme qu'envoie Okta pour le déprovisionnement).
- **Retirer tous les membres :** `op: "remove"` avec `path: "members"` et sans valeur vide le groupe.

Une valeur `members` qui n'est pas un tableau est refusée avec `400 invalidValue`.

Un `PUT` ou `PATCH` d'un groupe supprimé pendant l'application de la requête répond `404` et ne fait pas réapparaître le groupe.

### Correspondance groupe-rôle {#group-to-role-mapping}
L'appartenance à un groupe SCIM peut accorder des rôles applicatifs. Les correspondances sont stockées à raison d'une ligne par paire (groupe, rôle), et un groupe peut accorder plusieurs rôles. Elles sont résolues à l'**émission des jetons** : les rôles effectifs d'un utilisateur sont ses rôles attribués directement plus les rôles de chaque groupe mappé auquel il appartient, si bien qu'ajouter ou retirer un membre d'un groupe prend effet au jeton suivant sans toucher à l'enregistrement de l'utilisateur. Un store de correspondances vide n'a aucun effet.

Les correspondances sont conservées via `IScimGroupRoleMappingStore` (implémenté par les fournisseurs de stockage Azure et AWS ; une implémentation en mémoire est enregistrée par défaut dans les autres cas) et sont gérées par l'interface d'administration de l'application hôte, et non via l'API SCIM elle-même.

En option, un client pour lequel `IncludeGroupsInTokens` est activé reçoit aussi les noms d'affichage des groupes SCIM de l'utilisateur sous forme de revendication `groups` dans les jetons émis.

## SCIM limité à une organisation {#organization-scoped-scim}

Un identifiant limité à une organisation provisionne une seule [organisation](organizations). Ses utilisateurs sont les membres de cette organisation, et ses groupes lui appartiennent. Ailleurs sur cette page, là où les deux types diffèrent, le texte décrit un jeton limité à un client.

### Portée {#scope}

| Identifiant | Comment il est créé | Limité à |
|---|---|---|
| Un jeton de la bibliothèque qui est `organizationScoped` | `POST /api/v1/scim/tokens` | son `organizationId` |
| Un jeton d'un [émetteur externe](#external-issuers) | le fournisseur d'identité le signe | l'organisation qui détient son locataire |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationScoped` sans `organizationId` donne `400 invalid_request`. Un `organizationId` qui ne désigne aucune organisation donne `400 unknown_organization`.
- Un jeton qui n'a qu'un `organizationId` n'est **pas** limité. Il [étiquette](#tagging-a-connectors-users-with-an-organization) ce qu'il crée et la propriété reste fondée sur le client. Un jeton créé avant l'existence de `organizationScoped` n'est pas limité.
- Chaque jeton listé indique `organizationScoped`.
- La valeur d'un jeton limité à une organisation commence par `authagonal_org_`, et un nœud en v0.32.0 ou antérieure lui répond `401`.

Les deux identifiants voient les mêmes membres et les mêmes groupes de leur organisation, et rien d'aucune autre. Un jeton limité à un client ne voit jamais un compte ou un groupe qu'un jeton limité à une organisation a créé.

Un jeton de la bibliothèque limité à une organisation garde son `clientId` : ses `allowedEmailDomains` et `Scim:Clients:{clientId}:AllowedEmailDomains` limitent donc toujours `userName` et `email` : un `POST` hors de ces domaines donne `400`, et un `PUT` ou un `PATCH` ne déplace pas une adresse hors d'eux. Le jeton d'un émetteur externe n'a pas de telle limite.

| Statut | Quand |
|---|---|
| `401` | le jeton est inconnu, révoqué ou expiré ; son client est absent ou désactivé ; son organisation n'existe plus ; un jeton externe échoue à un contrôle, ou aucune organisation ne détient son locataire |
| `403` | l'organisation est désactivée |
| `429` | plus de 200 requêtes en une minute pour une organisation, tous ses identifiants confondus |
| `503` | les clés de l'émetteur ou un store ne peuvent pas être lus ; `Retry-After: 30` |

### Émetteurs externes {#external-issuers}

Un fournisseur d'identité peut envoyer son propre jeton d'accès au lieu d'un jeton de la bibliothèque. Listez les émetteurs que vous acceptez sous `Scim:ExternalIssuers`. Cet exemple accepte les jetons v1 de Microsoft Entra :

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

Reprenez les valeurs de `Audiences` et de `appid` d'un jeton qu'envoie votre annuaire.

| Clé | Signification |
|---|---|
| `Name` | Obligatoire, unique sans tenir compte de la casse. Les paramètres d'une organisation désignent l'émetteur par ce nom. |
| `MetadataAddress` | Obligatoire. L'adresse `https` du document de métadonnées OpenID qui désigne les clés de signature. |
| `Issuer` | Obligatoire. Le `iss` attendu, avec `{tenantid}` exactement une fois. |
| `Audiences` | Au moins une. Le jeton doit porter l'une d'elles. |
| `TenantClaim` | La revendication qui contient l'identifiant du locataire. Par défaut `tid`. |
| `RequiredClaims` | Revendications que le jeton doit porter, chacune avec la seule valeur permise. |
| `AllowDelegatedTokens` | Par défaut `false` : un jeton émis pour une personne connectée, jeton d'accès ou jeton d'identité, est refusé. |

L'hôte ne démarre pas avec une entrée incomplète ou avec une clé mal orthographiée sous `Scim:ExternalIssuers`.

Un jeton est accepté lorsque toutes ces conditions sont réunies :

- il est signé par l'une des clés de l'émetteur avec `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES256`, `ES384` ou `ES512` ;
- il a un `exp`, est dans sa période de validité et porte l'une des `Audiences` ;
- `iss` est égal à `Issuer` avec la revendication de locataire du jeton à la place de `{tenantid}` ;
- sauf si `AllowDelegatedTokens` est activé, il n'a pas de `scp` et montre qu'il est le jeton propre d'une application : il n'a pas de `nonce`, et soit il indique `idtyp: app`, soit il nomme un client (`appid`, `azp` ou `client_id`) et son `sub` est absent, est ce client, ou est égal à son `oid` alors que le jeton ne porte aucun claim `scope`. Pour un fournisseur dont les jetons d'application n'entrent dans aucun de ces deux cas, activez `AllowDelegatedTokens` avec des `RequiredClaims` que seul le jeton de l'application porte ;
- chaque revendication de `RequiredClaims` correspond.

Définissez `RequiredClaims`. Sans cela, toute application capable d'obtenir un tel jeton pour un locataire détenu par une organisation est acceptée.

Les clés de signature sont mises en cache pendant `Cache:OidcDiscoveryCacheMinutes`. Un identifiant de clé inconnu les fait récupérer à nouveau, au plus une fois en 30 secondes. Si elles ne peuvent pas être récupérées, les clés en cache servent pendant 24 heures au maximum.

### Paramètres de l'organisation {#organization-settings}

Une organisation indique quels locataires sont les siens, et comment les noms de son annuaire correspondent aux rôles, à `/api/v1/organizations/{id}/scim` (l'[API d'administration](admin-api#scim-settings) donne les routes et les codes d'erreur) :

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Un locataire d'un émetteur appartient à une seule organisation. Une modification s'applique à la requête SCIM suivante sur chaque instance.

### Membres {#members}

- `GET /scim/v2/Users` liste tous les membres de l'organisation, quelle que soit la manière dont ils l'ont rejointe. `active` vaut `true` lorsque l'appartenance est `active` et que le compte n'est pas fermé.
- L'appartenance conserve le nom que l'annuaire donne à la personne, dans `scim` : `userName`, `externalId` et `createdAccount` (SCIM a créé le compte ; un annuaire qui supprime la personne puis la recrée le conserve). L'[API des membres](admin-api#list-members) l'affiche. Dans SCIM, `userName` est cette valeur, sinon l'adresse e-mail du compte. `refusedUserName` est un nom que l'annuaire a envoyé et qui n'a pas été appliqué ([Modifier des personnes](#changing-people)). Dès qu'une requête a modifié les `roles` de la personne, `roleNames` conserve les noms que l'annuaire a attribués : en retirer un n'enlève que ce qu'aucun autre nom attribué ne donne.
- `userName eq` compare cette valeur, puis l'adresse e-mail, puis un `userName` que l'appartenance retient comme refusé (`scim.refusedUserName`, voir [Modifier des personnes](#changing-people)), sans tenir compte de la casse. `externalId eq` compare cette valeur à l'identique.
- `startIndex` et `count` fonctionnent (100 par défaut, 200 au maximum ; `count=0` ne renvoie que le total), tout comme `cursor`. `totalResults` est toujours le total.

### Ajouter des personnes {#adding-people}

`POST /scim/v2/Users` répond `201` lorsqu'il crée un compte, en ajoute un existant ou relie un membre que l'annuaire n'avait pas encore nommé.

- `userName` est obligatoire. Son domaine doit être un [domaine vérifié](organizations#verified-domains-and-automatic-membership) de cette organisation, ou un sous-domaine qu'aucune autre organisation n'a vérifié. Sinon : `400 invalidValue`. Un domaine dont la revendication est [caduque](organizations#re-checking-a-verified-domain) n'admet personne de nouveau, pas même dans un sous-domaine qui n'est pas vérifié pour lui-même : un utilisateur qui n'est pas déjà un membre actif ou suspendu de l'organisation donne donc aussi `400 invalidValue`, tandis qu'un membre que l'annuaire n'a pas encore désigné est rattaché. Une adresse de ce domaine n'est ni confirmée ni un motif pour faire entrer un compte venu d'ailleurs.
- L'adresse e-mail du compte est l'e-mail principal, sinon l'e-mail professionnel, sinon `userName`. La règle de domaine de `userName` ci-dessus ne s'applique pas à cette adresse : un nouveau compte peut en avoir une extérieure aux domaines vérifiés de l'organisation, ou dans un domaine caduc.
- Un compte existant avec cette adresse rejoint l'organisation. La réponse est `409 uniqueness` si le compte n'est pas membre, que son adresse n'est pas dans le domaine de cette organisation et qu'il n'a pas été créé pour cette organisation. Une personne que l'annuaire avait liée quand un administrateur l'a retirée peut être ajoutée de nouveau.
- Un compte existant qui n'a jamais confirmé son adresse perd, juste avant que l'annuaire de cette organisation le lie pour la première fois, tout ce qui permettait jusque-là de s'y connecter : mot de passe, seconds facteurs, connexions externes, sessions et autorisations. Lorsqu'une authentification d'entreprise retirée de cette façon envoie une autre adresse que celle du compte, la connexion suivante de la personne par ce moyen ne trouve ni la connexion externe ni le compte et crée un second compte (avec les comptes juste-à-temps désactivés, elle est refusée avec `access_denied`). Pour revenir en arrière, [liez l'identifiant](admin-api#link-external-identity) au premier compte (`POST /api/v1/profile/{userId}/identities`, avec le `provider` et le `providerKey` que le second compte liste dans `externalLogins`). Le compte enregistre qu'il a été [adopté](self-service-sso#adopting-an-account-that-never-confirmed-its-email) : supprimer une personne adoptée de cette façon puis la créer à nouveau ne retire donc rien, pas plus que rajouter une personne qu'un administrateur a retirée alors que l'annuaire l'avait liée. Un compte lié par une version antérieure ne porte pas cet enregistrement : si l'organisation n'en a pas non plus (le `DELETE` a supprimé l'appartenance, ou un administrateur a retiré ou ajouté la personne avant cette version), la création suivante compte comme la première. Une création que les applications refusent ne change rien. Pour une personne invitée dans cette organisation qui n'a pas encore accepté, le lien d'invitation reste valable, sauf si le compte détient aussi un jeton de changement de mot de passe non utilisé, remis par une connexion : celui-ci est supprimé et le lien avec lui, il faut alors renvoyer l'invitation.
- Un membre déjà relié donne `409`. Il en va de même pour un `userName` ou un `externalId` qu'un autre membre de cette organisation possède. L'exception est un `PUT` ou un `PATCH` qui désactive la personne, voir plus bas.
- Un nouveau compte a son `organizationId` défini sur l'organisation, sauf si son adresse e-mail est dans le domaine vérifié d'une autre organisation. Son adresse e-mail n'est confirmée que si elle est dans le domaine de l'organisation, ou si une application de provisionnement répond `emailVerified`.
- Cet annuaire ne modifie jamais le nom ni l'adresse e-mail d'un compte situé sur le domaine d'une autre organisation, et ne peut pas déplacer un compte vers une telle adresse. Une fois une telle personne supprimée, l'ajouter de nouveau donne `409`.
- `active` omis vaut `true` pour une personne que l'on ajoute. Il accepte un booléen ou les chaînes `"True"` et `"False"`.

### Modifier des personnes {#changing-people}

`PUT` et `PATCH` sur une personne qui n'est pas membre donnent `404`.

- `active: false` suspend l'appartenance ; `active: true` la rend `active`.
- `active: true`, par un `PUT` ou un `PATCH`, sur quelqu'un qui n'est pas déjà un membre actif ou suspendu exige ce que le `POST` exige, de l'adresse actuelle du compte, de tout `userName` que l'appartenance conserve (un `userName` refusé compris) et de celui que donne la requête : chacun doit être dans un domaine que cette organisation a vérifié (le domaine vérifié le plus précis décide, un sous-domaine vérifié par une autre organisation n'est donc pas le sien), que les domaines propres au jeton autorisent, et dont la revendication n'est pas [caduque](organizations#re-checking-a-verified-domain). Sinon `400 invalidValue`, comme pour le `POST`. Cela vise une personne invitée qui n'a pas accepté, et une personne laissée suspendue par une adhésion qui n'a admis personne. Désactiver une telle personne alors que l'une de ces vérifications la refuse la laisse parmi celles qui n'ont jamais été admises, et un `POST` ultérieur qui ne mentionne pas `active` la laisse désactivée. La lier ensuite, par un `PUT` ou par un `PATCH` de `externalId` ou de `userName`, n'y change rien, et redire qu'elle est désactivée non plus. Ainsi, une personne invitée à une adresse hors des domaines de cette organisation, puis liée par l'annuaire, n'est pas activée par lui : un `PUT` ou un `PATCH` de `active: true` répond `400`, et un `POST` `409`. Elle devient active en acceptant l'invitation, ou lorsqu'un administrateur l'active. Une fois que l'annuaire l'a désactivée, l'invitation ne peut plus être acceptée et seul un administrateur l'active. Un `DELETE` supprime l'appartenance : ensuite, accepter l'invitation ne fait plus de cette personne un membre, un `POST` répond toujours `409`, et un administrateur doit l'ajouter de nouveau. Une personne désactivée qui est membre (notamment une personne que l'annuaire a créée, ou invitée, puis désactivée alors que ces vérifications passaient) reste membre : `active: true` la réactive sans ces vérifications, même si son domaine est devenu caduc depuis. C'est voulu : réactiver un membre n'est pas une nouvelle admission. Un changement d'adresse à l'intérieur d'un domaine caduc laisse la nouvelle adresse non confirmée, y compris pour un membre : voir [nouvelle vérification d'un domaine vérifié](organizations#re-checking-a-verified-domain).
- `PUT` efface le nom, la langue et le `externalId` qu'il omet ; `PATCH` les conserve. Aucun des deux n'efface `userName`, et les rôles ne changent que si `roles` est envoyé.
- `PATCH` accepte `add` et `replace`, avec ou sans `path`, `remove` uniquement avec `path`, et des chemins filtrés tels que `emails[type eq "work"].value`. Retirer `userName` ou `active`, ou écrire `id`, `meta` ou `groups`, donne `400 mutability`.
- L'adresse e-mail suit un nouveau `userName` seulement là où l'ancien `userName` était l'adresse e-mail. Si l'adresse n'est alors pas déplacée (la personne n'a pas accepté une invitation, la revendication d'un domaine est caduque, une autre des règles ci-dessous ou les domaines du jeton la refusent), ce `userName` n'est pas enregistré non plus : la réponse montre le précédent, et la même requête envoyée une fois le refus levé déplace l'adresse. L'appartenance retient le nom refusé dans `scim.refusedUserName`, de sorte qu'un annuaire qui ne conserve aucun `externalId` retrouve tout de même la personne : `userName eq` le trouve aussi bien que le précédent, et un `POST` avec ce nom, ou la modification d'un autre membre vers ce nom, répond `409`. Un nom qui est l'adresse d'un autre compte n'est pas retenu, et un nom qui devient plus tard l'adresse d'un compte ne correspond plus : il est à cette personne, et un `POST` avec ce nom la crée. Il est abandonné quand le nom est appliqué ou que l'annuaire en envoie un autre. Lorsque la requête donne un nouveau `userName` avec une valeur `emails` nouvelle et différente, le `userName` est enregistré tel qu'envoyé bien que l'adresse reste, et la même requête envoyée une fois le refus levé déplace l'adresse vers la valeur `emails`. Une adresse qui est bien déplacée doit être [prouvée](#a-change-of-address).
- Un `userName`, un `externalId` ou une adresse e-mail que quelqu'un d'autre possède donne `409`. L'exception est un `PUT` ou un `PATCH` avec `active: false` : un `userName` ou un `externalId` qu'un autre membre possède reste inchangé, de même qu'une adresse e-mail qu'un autre compte possède ou qui n'est pas valide (pas de `400 invalidValue`), le reste de la requête s'applique, et la réponse montre les valeurs enregistrées.
- `active: true` sur quelqu'un dont la création n'a jamais abouti est refusé comme une création, avec `400 invalidValue`, tant que la revendication de son domaine est [caduque](organizations#re-checking-a-verified-domain).
- L'adresse d'une personne qui a une invitation ouverte, de cette organisation ou d'une autre, n'est pas déplacée. Une requête qui la déplacerait n'écrit ni le nom, ni la langue, ni l'e-mail, et la réponse montre ce qui est enregistré. Un annuaire ne clôt jamais une invitation : activer ou désactiver la personne, la retirer puis la créer à nouveau la laissent ouverte ([Invitations](organizations#invitations) dit ce qui la clôt).

Un compte peut appartenir à plusieurs organisations. Celle-ci ne peut écrire le **nom, la langue et l'adresse e-mail** que lorsque l'adresse du compte, ainsi que la nouvelle, sont dans son domaine vérifié, ou lorsque SCIM a créé le compte pour elle, qu'aucune des deux adresses n'est dans le domaine vérifié d'une autre organisation et qu'aucune autre organisation n'a cette personne. Sinon, ces modifications sont acceptées sans être appliquées, et la réponse montre ce que contient le compte. `active`, `roles`, `userName` et `externalId` s'appliquent toujours. Tant que la revendication du domaine de l'adresse actuelle du compte est [caduque](organizations#re-checking-a-verified-domain), le domaine seul ne déplace aucune adresse : une nouvelle adresse n'est écrite que si SCIM a créé le compte pour cette organisation.

La bibliothèque ne conserve aucun attribut d'entreprise, ni adresses, numéros de téléphone ou photo provenant de SCIM. Ceux-ci, et les autres attributs qu'elle ne conserve pas, sont acceptés et ignorés.

### Les comptes et `active` {#accounts-and-active}

`Scim:DeactivateAccounts` (par défaut `false`) indique si un annuaire ferme aussi des comptes :

| Requête | Désactivé | Activé, pour un compte que l'organisation gère |
|---|---|---|
| `active: false` | suspend l'appartenance | ferme aussi le compte |
| `DELETE` | supprime l'appartenance | ferme aussi le compte |
| `active: true`, ou un `POST` qui ajoute la personne | rend l'appartenance `active` | ouvre aussi un compte fermé |

Un compte fermé ne peut pas se connecter, et ses sessions et octrois sont révoqués. **Un compte fermé arrête la personne dans toutes les organisations.** Le compte n'est jamais supprimé.

C'est l'**adresse e-mail** du compte, et non son `userName`, qui décide si l'organisation le gère :

- dans un domaine vérifié de cette organisation : géré ;
- dans un domaine vérifié d'une autre organisation : non géré, quel que soit le `userName` ;
- dans aucun domaine vérifié : géré seulement si le compte a été créé pour cette organisation (`createdAccount`, ou le `organizationId` du compte). Un hôte qui importe des personnes doit définir l'un des deux.

Tant que la revendication sur le domaine est [caduque](organizations#re-checking-a-verified-domain), un compte qui détient une invitation à cette organisation que personne n'a acceptée, et qui n'a pas été créé pour elle, n'est pas géré : il peut appartenir au nouveau détenteur du domaine.

Pour un compte que l'organisation ne gère pas, `active` et `DELETE` ne modifient que l'appartenance, et aucun des deux n'ouvre un compte fermé. L'organisation ouvre un compte fermé qu'elle gère, quel que soit celui qui l'a fermé. Désactiver à nouveau le paramètre n'ouvre le compte de personne. Les jetons limités à un client n'en sont pas affectés.

`DELETE` retire aussi la personne des groupes de l'organisation, répond `204`, et donne `404` s'il est répété. Comme pour un retrait par l'API, le champ `organizationId` du compte est aussi vidé lorsqu'il désigne cette organisation et que l'adresse e-mail du compte appartient à l'un des domaines vérifiés de l'organisation. Sinon la valeur est conservée, pour que l'annuaire puisse rajouter la même personne. Lorsque cette valeur, ou `AllowAutoMembership` pour une adresse du domaine, la ferait tout de même entrer, l'appartenance n'est pas supprimée mais conservée en [`removed`](organizations#granting-membership) : aucun jeton ne désigne l'organisation pour elle, SCIM et l'API des membres ne la montrent pas, et une connexion ne la rajoute pas. (Une organisation dont `RequireMembershipForTokens` est désactivé reste désignée dans une requête qui la demande.) Dans les autres cas, l'appartenance est supprimée, et la personne redevient membre si `AllowAutoMembership` est activé plus tard ou si elle se connecte par la connexion SSO propre à l'organisation. `DELETE` n'appelle aucune application de provisionnement : une application l'apprend par l'[événement](organizations#organization-events) `organization.member.removed`.

### Contrôle des places {#seat-check}

Lorsque `active` active quelqu'un (un nouveau membre, un membre invité ou suspendu, ou un compte fermé que l'on ouvre), chaque application de provisionnement est d'abord interrogée : [Admission dans une organisation](provisioning#organization-admission). Un refus donne `400 invalidValue` avec le motif de l'application. Tout autre échec donne `503`, et la requête peut être renvoyée.

### Rôles {#roles}

Les utilisateurs limités à une organisation ont des `roles`. Une table de correspondance transforme les noms de l'annuaire en [rôles d'organisation](organizations#organization-scoped-roles). L'hôte définit une valeur par défaut pour toutes les organisations :

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- Le `roleMap` propre à une organisation remplace l'intégralité de `Scim:RoleMap`. Son `defaultRole` passe avant `Scim:DefaultRole`, et `Member` est utilisé quand aucun des deux n'est défini. Les noms sont comparés sans tenir compte de la casse. La bibliothèque ne fournit aucune table.
- L'annuaire ne gère que les rôles que la table nomme, et le rôle par défaut. Tout autre rôle, tel que `AccountOwner`, n'est jamais ajouté ni retiré.
- Une valeur que la table ne nomme pas est ignorée et journalisée. Un membre qui se retrouve sans rôle géré reçoit le rôle par défaut.
- Dans une réponse, `roles` liste les noms de la table pour les rôles que la personne détient. Le premier est marqué `primary`.
- Un `remove` par filtre accepte `roles[value eq "…"]` ou `roles[primary eq "…"]`. Tout autre filtre donne `400 invalidFilter`.

### Groupes {#groups}

- Les groupes appartiennent à l'organisation. Tous ses identifiants limités à une organisation voient les mêmes ; tout autre groupe donne `404`.
- Chaque membre d'un groupe doit être membre de l'organisation. `POST` et `PUT` sont refusés en bloc avec `400 invalidValue`, en nommant chaque membre refusé. `PATCH` applique les autres, puis répond `400`.
- `externalId` est unique au sein de l'organisation. `Auth:MaxScimGroupsPerClient` est le nombre maximal de groupes qu'une organisation peut avoir (`403`), et `Auth:MaxScimGroupMembers` s'applique.
- `groupRoles`, dans les paramètres de l'organisation, associe à des rôles le `displayName` d'un groupe, sans tenir compte de la casse. Ils comptent comme les autres rôles du membre et sont conservés à part : voir [Rôles propres à une organisation](organizations#organization-scoped-roles). Les `roles` de SCIM ne les montrent pas.
- La [correspondance groupe-rôle](#group-to-role-mapping) à l'échelle du locataire ne lit jamais les groupes d'une organisation.
- La revendication `groups` ne liste les groupes d'une organisation que sur un jeton émis pour cette organisation à un membre `active`.
- Les applications avec `ReceiveGroups` sont interrogées sur chaque modification : [Rappels de groupes](provisioning#group-callbacks).
- `503` signifie qu'une application ou un store a échoué. Renvoyez la requête.

### Audit et événements {#audit-and-events}

L'acteur d'audit est `scim:{clientId}/token/{tokenId}` pour un jeton de la bibliothèque et `scim:organization:{orgId}` pour un jeton externe. Les actions sont `scim.organization_member_added`, `scim.organization_member_linked`, `scim.user_created`, `scim.user_replaced`, `scim.user_patched`, `scim.user_deleted`, `scim.group_created`, `scim.group_replaced`, `scim.group_patched` et `scim.group_deleted`, chacune avec l'identifiant de l'organisation.

`IAuthHook` est informé d'un nouveau compte et d'un compte modifié, jamais d'une suppression. Les changements d'appartenance déclenchent les [événements d'organisation](organizations#organization-events). Une modification du seul `userName` ou `externalId` n'en déclenche aucun, pas plus qu'une requête refusée.

## Un changement d'adresse {#a-change-of-address}

Un annuaire envoie la même requête lorsqu'il renomme une personne et lorsqu'il transmet un compte à quelqu'un d'autre. Dès qu'un `PUT` ou un `PATCH` SCIM donne à un compte une autre adresse e-mail, rien de ce que le compte avait auparavant ne l'ouvre donc plus tant que la nouvelle adresse n'est pas prouvée. Cela vaut pour un jeton limité à un client, et pour l'annuaire d'une organisation là où il [peut écrire l'adresse](#changing-people).

Un changement de casse n'est pas un changement d'adresse. Un compte ramené, tant que la nouvelle adresse n'est pas prouvée, à la dernière adresse pour laquelle il a été prouvé s'ouvre comme auparavant. Les sessions terminées restent terminées.

Un annuaire à jeton limité à un client qui envoie une adresse dans `userName` et une autre dans `emails`, dans des requêtes `PATCH` distinctes, change à chaque fois l'adresse du compte, et chaque changement déconnecte la personne.

### Tant que l'adresse n'est pas prouvée {#until-the-address-is-proven}

- La personne est déconnectée. Les jetons de rafraîchissement, les codes d'autorisation, les codes d'appareil et les liens déjà envoyés cessent de fonctionner. `/connect/authorize`, l'approbation d'un appareil, le fait de donner un consentement, la réponse à une demande d'approbation et la modification des seconds facteurs refusent immédiatement une session antérieure. Ailleurs, elle dure jusqu'à sa prochaine vérification du tampon de sécurité (`Auth:SecurityStampRevalidationMinutes`, 30 par défaut), et jusque-là elle peut encore lire la session et la liste des applications (`GET /api/auth/session`, `GET /api/auth/apps`), lire et modifier le profil, lister et révoquer les consentements et les grants, lister les demandes d'approbation, consulter et refuser un code d'appareil, se déconnecter et, avec des [sessions côté serveur](auth-api#sessions-self-service), lister les sessions du compte et y mettre fin, y compris celles ouvertes depuis le changement, avec leurs jetons de rafraîchissement.
- `/connect/userinfo` refuse un jeton d'accès antérieur avec `401`, un échange de jetons en refuse un comme `subject_token` avec `invalid_grant`, et l'[introspection](auth-api#token-introspection-rfc-7662) répond `active: false`. Comme `actor_token`, dont on vérifie seulement qu'il s'agit d'un jeton valide du client appelant, un jeton antérieur est accepté et ne change rien au résultat. Une API qui vérifie elle-même les jetons d'accès en accepte un jusqu'à son expiration.
- L'introspection répond `active: false` pour chaque jeton du compte jusqu'à ce que l'adresse soit prouvée, y compris un jeton qu'un administrateur a émis depuis le changement.
- La preuve ne ramène rien. Un jeton d'accès ou un jeton de rafraîchissement antérieur reste refusé, de même que ce qui est échangé à partir d'une connexion ou d'une approbation d'appareil qui était en cours au moment où l'adresse a changé.
- Au bon mot de passe, ou à une passkey, la réponse est `403 address_changed`. Un mauvais mot de passe reçoit la même réponse qu'auparavant.
- Une authentification d'entreprise que le compte possède déjà, lorsqu'elle ne prouve pas l'adresse, est renvoyée avec [`error=address_changed`](auth-api#sign-in-rule-refusals).
- Lorsqu'une réinitialisation de mot de passe [ne permet pas d'entrer](#how-the-person-gets-back-in), une authentification d'entreprise dit à la place `address_changed_contact_admin`, de même qu'une passkey sous une règle de connexion qui exclut le mot de passe et autorise encore les passkeys. Un mot de passe à cet endroit, et une passkey sur un domaine routé ou sous une règle qui exclut les passkeys, reçoivent la même réponse que pour n'importe quel compte ; sous une règle qui n'autorise qu'une authentification d'entreprise, il s'agit de `403 sign_in_method_not_allowed`. L'application de connexion affiche le nouveau code sans lien de réinitialisation.
- `EmailConfirmed` et `email_verified` n'indiquent pas si l'adresse est prouvée. Un changement fait par un jeton limité à un client les laisse tels qu'ils étaient. L'annuaire d'une organisation confirme la nouvelle adresse uniquement lorsqu'elle se trouve sur le domaine vérifié de l'organisation et que cette revendication n'est pas [caduque](organizations#re-checking-a-verified-domain).

### Comment la personne retrouve l'accès {#how-the-person-gets-back-in}

Une authentification d'entreprise que le compte possède déjà, et la confirmation par un administrateur, conservent les moyens de connexion du compte et révoquent ses grants une fois de plus, en conservant les liens de mot de passe envoyés à la nouvelle adresse.

**Avec une authentification d'entreprise que le compte possède déjà.** Une seule connexion par celle-ci ouvre le compte, qui conserve son mot de passe, ses passkeys, ses seconds facteurs et ses authentifications d'entreprise. Le fournisseur doit envoyer la nouvelle adresse et ne doit pas dire `email_verified: false`. Le domaine ne doit pas être routé vers une autre connexion. Et la connexion doit être une connexion qui pourrait [adopter le compte](self-service-sso#domains-an-organization-has-verified) par cette adresse, ou une connexion de confiance pour elle : elle appartient à l'organisation qui a vérifié le domaine, au titre d'une revendication non caduque, ou elle n'appartient à aucune organisation et soit mentionne le domaine dans `AllowedDomains`, soit aucune organisation ne l'a vérifié. Lorsque le fournisseur identifie les personnes par leur adresse, l'ancienne adresse reste là aussi sur le compte comme authentification : [retirez-la](#what-an-administrator-can-do) avant que cette adresse ne passe à quelqu'un d'autre.

Sur une connexion sans organisation et sans `AllowedDomains`, sur un domaine qu'aucune organisation n'a vérifié, cette preuve n'est que la parole du fournisseur, y compris lorsque le fournisseur ne dit pas si l'adresse est vérifiée. Lorsqu'un fournisseur laisse les gens modifier leur propre adresse, donnez à la connexion des `AllowedDomains`, ce qui refuse tout autre domaine, ou vérifiez le domaine, ce qui empêche une connexion d'y prouver une adresse à moins qu'elle n'appartienne à cette organisation ou ne mentionne le domaine. Ni l'un ni l'autre n'empêche une personne de choisir l'adresse d'un collègue dans un domaine pour lequel la connexion est de confiance : le fournisseur doit donc être un fournisseur chez qui seul un administrateur peut changer l'adresse.

**Avec une réinitialisation de mot de passe.** [Mot de passe oublié](auth-api#forgot-password) envoie un lien à la nouvelle adresse, y compris pour un compte sans mot de passe. Une réinitialisation ne permet pas d'entrer lorsque le domaine de la nouvelle adresse est routé vers une connexion, ou qu'une [règle de connexion](organizations#sign-in-rules) exclut le mot de passe : on ne peut pas s'y connecter avec un mot de passe, et rien n'est envoyé. La réinitialisation retire d'abord l'ancien mot de passe, les seconds facteurs, les passkeys et les authentifications d'entreprise : la personne les reconfigure donc.

**Comme une nouvelle personne.** Une réinitialisation de mot de passe, une première connexion par une authentification d'entreprise que le compte n'avait pas et un compte [revendiqué par inscription](user-upgrade) comptent tous comme quelqu'un de nouveau : ce que le compte avait auparavant est retiré, puis il s'ouvre. Lorsqu'une réinitialisation ne permet pas d'entrer, le compte ne peut pas non plus être revendiqué par inscription. Un fournisseur qui identifie une personne par son adresse (un NameID SAML `emailAddress`, ou un `sub` qui est l'adresse) envoie une nouvelle authentification après un changement d'adresse : c'est donc ce que reçoivent ses utilisateurs. Lorsque la connexion ne peut pas adopter le compte, cette connexion est refusée avec `access_denied`.

Une authentification d'entreprise ne fait pas entrer la personne lorsque :

- le fournisseur envoie une autre adresse que celle du compte : toujours l'ancienne, ou un alias qu'il envoie toujours. Confirmez l'adresse en tant qu'administrateur, avant toute réinitialisation de mot de passe, qui retirerait aussi l'authentification d'entreprise. Sur un domaine routé, la confirmation est alors le seul moyen de retrouver l'accès. La confirmation n'aide pas lorsque cette authentification d'entreprise n'est pas sur le compte : la personne ne l'a jamais utilisée, ou elle a été retirée par un administrateur, une réinitialisation de mot de passe ou une invitation renvoyée. Si la connexion crée des comptes (`JitProvisioningEnabled`), son authentification crée alors un second compte, vide. Les connexions ultérieures avec le même identifiant ouvrent elles aussi ce second compte, même lorsqu'elles envoient la nouvelle adresse. Si la connexion ne crée pas de comptes, l'authentification est refusée avec `access_denied`. Pour que l'authentification ouvre le premier compte, liez-la à ce compte (`POST /api/v1/profile/{userId}/identities`) : voir **Fusionner un second compte** ci-dessous.
- les `AllowedDomains` de la connexion ne mentionnent pas le nouveau domaine. La connexion est refusée avec `access_denied` tant qu'ils ne le mentionnent pas, et confirmer l'adresse n'y change rien.
- la personne appartient aussi à une autre organisation, et l'organisation de la connexion n'a pas vérifié le nouveau domaine ou cette revendication est caduque. Confirmez l'adresse, ou laissez la personne réinitialiser son mot de passe lorsqu'une réinitialisation permet d'entrer.
- le fournisseur identifie la personne par son adresse et la connexion ne peut pas adopter le compte. Le nouvel identifiant est une nouvelle authentification : confirmer ne suffit donc pas, et après la confirmation un compte sans mot de passe ne reçoit plus non plus de réinitialisation. Réinitialisez d'abord, lorsqu'une réinitialisation permet d'entrer, ou [liez le nouvel identifiant](admin-api#link-external-identity) (`POST /api/v1/profile/{userId}/identities`).

### Ce qu'un administrateur peut faire {#what-an-administrator-can-do}

**Confirmer l'adresse**, lorsque le compte est toujours celui de la même personne. Envoyez `PUT /api/v1/profile` avec `emailConfirmed: true` et la nouvelle adresse du compte dans `email`, y compris lorsque le compte apparaît déjà comme confirmé. Sans `email`, ou avec une autre adresse, la réponse est `409 confirmed_email_required` et rien ne change : un formulaire qui renvoie `emailConfirmed: true` à chaque enregistrement ne confirme donc pas une adresse que personne n'a regardée. `POST /api/v1/profile/confirm-email` fait de même avec le jeton d'un e-mail de vérification.

Lorsque le fournisseur identifie les personnes par leur adresse, l'ancienne adresse reste sur le compte comme authentification. Avant que cette adresse ne passe à quelqu'un d'autre, [retirez cette authentification](admin-api#unlink-external-identity) (`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`), sinon l'authentification d'entreprise de cette personne ouvre ce compte.

**[Renvoyer l'invitation](admin-api#resend-invite)** pour faire repartir le compte de zéro : ce qu'il avait est retiré et un lien est envoyé à la nouvelle adresse. Lorsqu'une réinitialisation [ne permet pas d'entrer](#how-the-person-gets-back-in), il est refusé avec `409 address_confirmation_required` et rien n'est retiré : le lien définirait un mot de passe qui ne permet de se connecter nulle part. Confirmez plutôt l'adresse.

**Fusionner un second compte**, lorsqu'une authentification d'entreprise en a créé un autre pour la même personne : [liez l'identifiant](admin-api#link-external-identity) au premier compte (`POST /api/v1/profile/{userId}/identities`, avec le `provider` et le `providerKey` que le second compte liste dans `externalLogins`), et confirmez l'adresse du premier compte lorsqu'elle est encore en attente. L'authentification d'entreprise ouvre alors le premier compte, et le second peut être [supprimé](admin-api#delete-user).

Un mot de passe défini par un administrateur ne prouve pas l'adresse. Il en va de même lorsque la personne suit le lien qu'un administrateur envoie avec [`send-verification-email`](admin-api#send-verification-email), qui ne part que vers une adresse non confirmée.

### Avant qu'une entreprise ne passe à un nouveau domaine {#before-a-company-moves-to-a-new-domain}

Configurez d'abord le nouveau domaine sur sa connexion. Ajoutez-le à `AllowedDomains`, lorsque la connexion en a, et pour une organisation [vérifiez-le](organizations#domain-verification). Changez ensuite les adresses dans l'annuaire. Une connexion qui a des `AllowedDomains` sans le nouveau domaine refuse tous ceux qui s'y trouvent.

### Une nouvelle personne a besoin d'une nouvelle entrée {#a-new-person-needs-a-new-entry}

Lorsqu'un compte doit passer à quelqu'un d'autre, ne renommez pas l'entrée de l'annuaire. Ajoutez une nouvelle entrée pour la nouvelle personne et supprimez l'ancienne. Une entrée renommée peut conserver l'identifiant avec lequel le fournisseur connecte la personne (le `sub` OIDC, ou un NameID SAML persistant). Il est alors pris pour le nouveau nom d'une même personne : la première authentification d'entreprise de la nouvelle personne ouvre le compte, sur lequel se trouvent encore le mot de passe, les passkeys et les seconds facteurs de la personne précédente.

### Ce qui est enregistré {#what-is-stored}

Tant que l'adresse n'est pas prouvée, le compte porte l'attribut personnalisé `authagonal:server_record_no_registration_can_write:address_moved_not_proven`. Un hôte avec son propre `IUserStore` doit persister `CustomAttributes`. Lorsque les autres attributs personnalisés du compte ne lui laissent pas de place, le changement d'adresse est refusé avec un `400 invalidValue` SCIM et rien n'est écrit. Une requête qui désactive la personne n'est pas refusée pour cela : l'adresse reste et le reste est appliqué. La requête d'un jeton limité à un client est appliquée de la même façon lorsque la personne était déjà inactive et le reste.

## Limitations connues {#known-limitations}

- **Taille des groupes :** un groupe est limité à `Auth:MaxScimGroupMembers` (10 000 par défaut), et le fournisseur de stockage a sa propre limite, car un groupe est un seul élément stocké : 1 Mio sur Azure Table Storage, ce qui contient les 10 000 par défaut, et 400 Ko sur DynamoDB, soit environ 10 500 membres avec des identifiants de 36 caractères. Un groupe que le fournisseur ne peut pas contenir est refusé avec `400` `invalidValue` et laissé tel quel.
- **Pas d'opérations en masse :** les utilisateurs et les groupes doivent être provisionnés individuellement.
- **Pas de tri :** les listes d'utilisateurs suivent l'ordre du stockage en pagination par curseur ; les listes de groupes sont triées par date de création.
- **Pas de gestion des mots de passe :** les utilisateurs provisionnés par SCIM s'authentifient uniquement par SSO.
- **Marquage, pas effacement :** `DELETE` désactive la ressource et la marque comme supprimée (un `GET` ultérieur renvoie 404, conformément au §3.6 de la RFC 7644) au lieu de supprimer définitivement l'enregistrement local de l'utilisateur. Pour un effacement, utilisez l'API d'administration.
- **Identifiants de client :** ne faites pas commencer un identifiant de client par `organization:`. Les groupes des organisations sont stockés sous ce préfixe.
- **Créations simultanées :** deux `POST` au même moment peuvent donner à deux membres d'une organisation le même `externalId`.
- **Un `externalId` pris pendant une création :** un `POST` sur `/scim/v2/Users` dont l'`externalId` est pris par un autre compte pendant son écriture répond `500`, et laisse le compte créé sans index `externalId` et non provisionné vers les applications. Un `POST` répété répond `409` à cause de son `userName`.
- **Une modification refusée deux fois :** un `PUT` ou `PATCH` qui perd un `externalId` au profit d'un autre compte, et ne peut pas rétablir le sien, parce qu'il a été réécrit entre-temps ou parce que l'adresse qu'il avait a depuis été prise, répond `500` alors que la modification reste appliquée, `externalId` du compte compris, tandis que l'index continue de désigner l'autre compte. Rien de ce qui suit l'écriture ne s'exécute : une modification qui a désactivé le compte laisse ses autorisations en place jusqu'à ce que la requête soit renvoyée ; elle répond alors `200`, les révoque et exécute les `IAuthHook`. L'index désigne toujours l'autre compte.

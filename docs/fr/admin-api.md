---
layout: default
title: API d'administration
locale: fr
---

# API d'administration

Les endpoints d'administration exigent un jeton d'accès JWT portant le scope `authagonal-admin` (configurable via `AdminApi:Scope`).

Tous les endpoints se trouvent sous `/api/v1/`.

## Obtenir le premier jeton d'administration {#bootstrapping-the-first-admin-token}

Chaque endpoint `/api/v1/*` exige un bearer token portant le scope d'administration, mais l'API d'administration elle-même (ainsi que l'[enregistrement dynamique de clients](client-registration)) **refuse de créer ou de modifier tout client détenant ce scope** (`403 forbidden_scope`) : un client créé à l'exécution ne peut donc jamais s'élever au rang d'administrateur. Le seul moyen d'émettre un jeton d'administration est un **client initialisé par la configuration** : les entrées de la section de configuration `Clients:` sont créées ou mises à jour au démarrage par `ClientSeedService`, et la configuration est de confiance ; la protection contre les scopes interdits ne s'applique qu'aux API d'exécution.

Déclarez dans `appsettings.json` (ou dans les variables d'environnement / le magasin de secrets équivalents) un client `client_credentials` doté du scope d'administration :

```json
{
  "Clients": [
    {
      "Id": "admin-cli",
      "Name": "Admin CLI",
      "ClientSecret": "a-long-random-secret",
      "GrantTypes": ["client_credentials"],
      "Scopes": ["authagonal-admin"]
    }
  ]
}
```

(`ClientSecret` est haché au démarrage ; fournissez plutôt `SecretHashes` si vous préférez ne conserver qu'une valeur déjà hachée dans la configuration. `ClientId`/`ClientName`/`AllowedGrantTypes`/`AllowedScopes` sont acceptés comme alias de `Id`/`Name`/`GrantTypes`/`Scopes`.)

Échangez ensuite les identifiants contre un jeton auprès de l'endpoint de jeton standard :

```bash
curl -X POST https://auth.example.com/connect/token \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials" \
  -d "client_id=admin-cli" \
  -d "client_secret=a-long-random-secret" \
  -d "scope=authagonal-admin"
```

```json
{ "access_token": "eyJhbGci...", "token_type": "Bearer", "expires_in": 1800, "scope": "authagonal-admin" }
```

L'octroi `client_credentials` valide le scope demandé par rapport aux `AllowedScopes` du client ; comme le client initialisé détient `authagonal-admin`, le jeton est émis. Utilisez-le sous la forme `Authorization: Bearer {access_token}` dans chaque appel d'administration :

```bash
curl https://auth.example.com/api/v1/clients -H "Authorization: Bearer eyJhbGci..."
```

Conservez le secret du client initialisé dans le magasin de secrets de votre déploiement ; sa rotation consiste en un changement de configuration suivi d'un redémarrage.

## Utilisateurs {#users}

### Obtenir un utilisateur {#get-user}

```
GET /api/v1/profile/{userId}
```

Renvoie le profil ainsi que ce dont une console de support a besoin pour diagnostiquer un problème de connexion :
`emailConfirmed`, `isActive`, `lockoutEnd`, `accessFailedCount`, `roles`, les
`externalLogins` liés et `hasPassword` (présence uniquement, jamais le hachage). Ce dernier fait la différence
entre « la personne a oublié son mot de passe » et « elle n'en a jamais eu, elle se connecte par SSO »,
deux situations qui appellent des conseils opposés.

Renvoie les détails de l'utilisateur, y compris les liens vers ses identités externes. `phone` est accompagné de `phoneNumberConfirmed`, qui indique si le numéro de téléphone est confirmé (repris par la [migration Duende](migration) depuis la colonne `PhoneNumberConfirmed` d'une source ; `false` pour tout autre utilisateur). Ce n'est pas une revendication de jeton ni de userinfo : `phone_number_verified` n'est pas émis.

### Existence d'un utilisateur {#user-exists}

```
GET /api/v1/profile/{userId}/exists
```

Renvoie `204` si l'utilisateur existe, `404` sinon (une vérification d'existence peu coûteuse, sans corps).

### Inscrire un utilisateur {#register-user}

```
POST /api/v1/profile/
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Crée un utilisateur et envoie un e-mail de vérification. Renvoie `409 user_exists` si l'adresse e-mail est déjà utilisée.

Champs optionnels réservés à l'administration : `userId` (identifiant fourni par l'appelant, `409 user_id_in_use` en cas de collision), `emailConfirmed` (crée l'utilisateur déjà vérifié, sans envoyer l'e-mail de vérification), `companyName`, `organizationId`, `phone`, `locale` et `customAttributes` (un dictionnaire de chaînes conservé sur l'utilisateur et transmis aux cibles de provisionnement).

`skipProvisioning: true` crée l'identité sans exécuter le provisionnement. Il est destiné à une application
first-party qui est ELLE-MÊME une cible de provisionnement et qui est déjà en train de configurer cet utilisateur : elle
appelle cet endpoint pour créer l'identité, et non pour être rappelée au sujet d'un utilisateur qu'elle est en train de
créer. Sans ce champ, cette application reçoit son propre Try pour un utilisateur à moitié construit, ne portant que les
attributs qui ont survécu à l'aller-retour, et, si elle s'en remet, finit par provisionner l'utilisateur deux fois.

### Modifier un utilisateur {#update-user}

```
PUT /api/v1/profile/
Content-Type: application/json

{
  "userId": "user-id",
  "firstName": "Jane",
  "lastName": "Smith",
  "organizationId": "new-org-id"
}
```

`userId` est obligatoire ; tous les autres champs sont optionnels, et seuls les champs fournis sont modifiés. La réponse contient `phone` et `phoneNumberConfirmed` à côté des autres champs du profil de l'utilisateur.

`isActive` désactive ou réactive le compte. `emailConfirmed` (également accepté sous la forme `emailVerified`)
marque l'adresse comme confirmée sans envoyer d'e-mail de vérification, lorsque la possession de l'adresse a été
établie d'une autre manière. Cela ouvre aussi un compte dont [un annuaire a changé l'adresse](scim#a-change-of-address),
en conservant ses moyens de connexion, y compris lorsque le compte apparaît déjà comme confirmé.
Un tel compte n'est confirmé que par une
requête qui nomme l'adresse à confirmer, dans `email` : sans ce champ, ou avec une autre adresse que celle du compte, la
réponse est `409 confirmed_email_required` et rien dans la requête n'est appliqué. `email` n'est lu pour rien d'autre et
ne change jamais l'adresse.

Modifier `organizationId`, ou désactiver le compte, déclenche :
- la rotation du SecurityStamp (invalide toutes les sessions par cookie dans un délai de 30 minutes)
- la révocation de tous les jetons de rafraîchissement

Un blocage qui ne prend effet qu'à la prochaine connexion n'est pas un blocage : c'est pourquoi la désactivation révoque
au lieu d'attendre l'expiration.

### Rechercher des utilisateurs {#search-users}

```
GET /api/v1/profile/search?q=jane&maxResults=20
```

Recherche par préfixe dans les index d'e-mail et de nom. Renvoie `{ "users": [ ... ] }`. Chaque utilisateur contient `phone` et `phoneNumberConfirmed`, tout comme les utilisateurs de [Obtenir un utilisateur par e-mail](#get-user-by-email) et de [Lister les utilisateurs](#list-users).

### Obtenir un utilisateur par e-mail {#get-user-by-email}

```
GET /api/v1/profile/by-email?email=jane@example.com
```

Recherche exacte, distincte de la recherche ci-dessus, qui procède par préfixe et peut renvoyer plusieurs personnes. Un appelant
qui fait correspondre « cette adresse » à « ce compte » attend une seule réponse ou aucune. `404` si cet utilisateur n'existe pas.

### Lister les utilisateurs {#list-users}

```
GET /api/v1/profile?organizationId=&count=100&continuationToken=
```

Liste de l'annuaire paginée par curseur ; renvoyez le `continuationToken` reçu pour obtenir la page suivante, et
arrêtez-vous lorsqu'il est nul. Des curseurs plutôt que des décalages, car le store pagine par jeton : un décalage
reparcourrait tout depuis le début à chaque page. Chaque utilisateur de la page contient `phone` et `phoneNumberConfirmed`.

### Utilisateurs existants parmi une liste {#which-users-exist}

```
POST /api/v1/profile/exists
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Renvoie le sous-ensemble des utilisateurs qui existent, plus `truncated: true` lorsque la requête dépassait la limite de 500 identifiants : l'appelant
est ainsi informé que son lot a été tronqué, au lieu de recevoir sans avertissement une réponse portant sur 500 identifiants sur 600. Sert à
rapprocher un ensemble d'identifiants de celui d'un autre système.

### Statut MFA de plusieurs utilisateurs {#mfa-status-for-many-users}

```
POST /api/v1/profile/mfa-status
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Renvoie `{ "statuses": { "a": true, "b": false }, "truncated": false }` : `true` signifie que l'utilisateur possède au moins un identifiant MFA ; une configuration inachevée ne compte pas. Limité à 500 identifiants ; `truncated: true` indique que la requête a été tronquée. Sert aux badges « utilise la MFA » d'une vue d'annuaire.

### Définir un mot de passe {#set-a-password}

```
POST /api/v1/profile/{userId}/set-password
Content-Type: application/json

{ "password": "N3w!Password" }
```

La procédure de support pour une personne qui n'a plus accès à son compte parce que l'adresse associée ne lui parvient plus. Soumis
à la politique de mot de passe. Révoque tous les jetons de rafraîchissement et fait tourner le security stamp : un changement de
mot de passe qui laisse les anciennes sessions actives n'a pas changé qui peut agir au nom de cette personne. Cela ne prouve pas une
[adresse qu'un annuaire a changée](scim#a-change-of-address) : un tel compte reste fermé tant que l'adresse n'est pas prouvée.

### Déverrouiller un utilisateur {#unlock-a-user}

```
POST /api/v1/profile/{userId}/unlock
```

Lève le verrouillage et remet à zéro son compteur de tentatives échouées, pour laisser la personne revenir tout de suite plutôt qu'au moment où
le verrouillage finit par expirer.

Définir un mot de passe, déverrouiller et modifier : un changement qui croise une autre écriture sur le compte est réappliqué au compte tel qu'il est alors, et répond `409` `concurrent_update` si le compte ne cesse de changer. Un changement d'organisation ou une désactivation qui reçoit cette réponse a déjà révoqué les jetons d'actualisation. De même, une définition de mot de passe qui reçoit cette réponse a déjà mis fin aux liens de réinitialisation du compte : elle y met fin avant d'écrire, pour qu'un lien suivi entre-temps ne puisse pas remplacer le mot de passe. Un champ envoyé avec la valeur que le compte avait lorsque la requête l'a lu reste tel que l'autre écriture l'a laissé, et un `emailConfirmed: true` envoyé pour une adresse que le compte a quittée depuis n'est pas appliqué (lorsqu'un annuaire l'a déplacée, la réponse est `409 confirmed_email_required`).

### Supprimer un utilisateur {#delete-user}

```
DELETE /api/v1/profile/{userId}
```

Supprime l'utilisateur, révoque tous ses octrois et le déprovisionne de toutes les applications en aval (au mieux).

### Confirmer l'e-mail {#confirm-email}

```
POST /api/v1/profile/confirm-email?token={token}
```

Marque l'adresse comme confirmée, avec le jeton d'un e-mail de vérification. Cela ouvre aussi un compte dont [un annuaire a changé l'adresse](scim#a-change-of-address), en conservant ses moyens de connexion.

### Envoyer l'e-mail de vérification {#send-verification-email}

```
POST /api/v1/profile/{userId}/send-verification-email
```

Envoie par e-mail le lien qui confirme l'adresse ; `400 already_confirmed` lorsqu'elle est déjà confirmée. Le lien mène à l'endpoint public `/api/auth/confirm-email` : le suivre n'ouvre donc pas un compte dont [un annuaire a changé l'adresse](scim#a-change-of-address).

### Lier une identité externe {#link-external-identity}

```
POST /api/v1/profile/{userId}/identities
Content-Type: application/json

{
  "provider": "saml:acme-azure",
  "providerKey": "external-user-id",
  "displayName": "Acme Corp Azure AD"
}
```

### Délier une identité externe {#unlink-external-identity}

```
DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
```

Encodez `provider` et `externalUserId` pour l'URL : une valeur contenant `/` s'envoie avec `%2F`, et une valeur contenant les caractères `%2F` eux-mêmes avec `%252F`. Seul un lien qui désigne cet utilisateur est supprimé ; la réponse est `204`, qu'il y en ait eu un ou non.

### Lister les organisations d'un utilisateur {#list-a-users-organizations}

```
GET /api/v1/profile/{userId}/organizations
```

Renvoie `{ "items": [ { "organizationId", "slug", "name", "status", "roles", "groupRoles" } ] }` : chaque organisation dont l'utilisateur a une appartenance, quel que soit son statut, sauf `removed`. `groupRoles`, les rôles que donnent les [groupes SCIM](scim#groups) de l'utilisateur, est omis lorsqu'il est vide. Une appartenance dont l'organisation n'existe plus est omise.

### Inviter un utilisateur {#invite-user}

```
POST /api/v1/profile/invite
Content-Type: application/json

{
  "email": "ada@acme.com",
  "firstName": "Ada",
  "lastName": "Lovelace",
  "locale": "en",
  "organizationId": "org_0123456789abcdef0123456789abcdef",
  "organizationRoles": ["Auditor"]
}
```

Seul `email` est obligatoire. Crée le compte (non confirmé, sans mot de passe utilisable) et envoie par e-mail un lien à usage unique, valable 7 jours, vers `/accept-invite`. Avec `organizationId` (l'identifiant de l'organisation, pas son slug), l'invitation concerne cette organisation : une appartenance `invited` est écrite avec `organizationRoles`, qui passe en `active` lorsque la personne invitée définit un mot de passe. L'e-mail est rédigé dans le premier `Accept-Language` de votre requête que la bibliothèque fournit, sinon dans `locale`, et à défaut en anglais. Voir [Organisations](organizations#inviting-people).

Renvoie `200` avec `{ "userId": "...", "email": "ada@acme.com" }` (adresse en minuscules). Un échec est `{ "error", "error_description" }` :

| Statut | `error` | Quand |
|---|---|---|
| 400 | `email_required` | `email` est absent ou vide |
| 400 | `invalid_email` | `email` n'est pas une adresse utilisable |
| 400 | `invalid_role` | un rôle d'organisation commence par `tenant:` ou `platform:` |
| 404 | `organization_not_found` | `organizationId` ne désigne aucune organisation |
| 409 | `user_already_exists` | l'adresse a déjà un compte |

### Renvoyer l'invitation {#resend-invite}

```
POST /api/v1/profile/{userId}/resend-invite
```

Génère un nouveau lien et l'envoie. Renvoie `200` avec `{ "sent": true }`. `404 user_not_found` pour un utilisateur inconnu, `400 already_accepted` une fois l'adresse confirmée (utilisez une réinitialisation de mot de passe, dont l'e-mail n'est envoyé qu'à un compte qui a un mot de passe) et `502 invite_email_failed` lorsque l'e-mail ne peut pas être envoyé. Tant qu'un [changement d'adresse](scim#a-change-of-address) fait par un annuaire n'est pas prouvé, il n'y a pas d'`already_accepted`, que l'adresse soit confirmée ou non : ce que le compte avait est retiré et le lien est envoyé à la nouvelle adresse. Lorsqu'aucun mot de passe ne permet de se connecter à cette adresse, parce que son domaine est routé vers une connexion d'entreprise ou qu'une [règle de connexion](organizations#sign-in-rules) exclut le mot de passe, la réponse est à la place `409 address_confirmation_required` et rien n'est retiré : [confirmez l'adresse](scim#what-an-administrator-can-do) (`PUT /api/v1/profile` avec `emailConfirmed: true` et cette adresse dans `email`). Tout compte qui n'est pas encore confirmé reçoit la même réponse lorsqu'une règle de connexion sur le domaine de son adresse exclut le mot de passe : rien n'est retiré et rien n'est envoyé. Lorsqu'une authentification d'entreprise a déjà créé un second compte pour la même personne, réunissez les deux. Prenez le `provider` et le `providerKey` que le second compte liste dans `externalLogins`, ajoutez-les au premier compte avec [Lier une identité externe](#link-external-identity), et confirmez l'adresse du premier compte si elle n'est pas encore prouvée. L'authentification d'entreprise ouvre alors le premier compte, et le second compte peut être supprimé. Lorsque l'adresse n'a jamais été confirmée et qu'aucune acceptation n'est enregistrée sur le compte pour son adresse actuelle, son mot de passe, ses connexions externes, ses seconds facteurs, ses sessions et ses grants, hormis les liens de mot de passe et d'invitation déjà envoyés, sont d'abord retirés. Un compte d'une version antérieure encore non confirmé n'a pas cet enregistrement, sauf si une authentification par une connexion de confiance l'a créé depuis la mise à niveau ; jusque-là, cela vaut aussi pour celui qui a accepté une invitation sous v0.32.0 uniquement en se connectant par une connexion : un nouvel envoi le fait repartir de zéro et la personne accepte de nouveau depuis l'e-mail. Voir [Organisations](organizations).

## Gestion de la MFA {#mfa-management}

### Obtenir le statut MFA {#get-mfa-status}

```
GET /api/v1/profile/{userId}/mfa
```

Renvoie le statut MFA et les méthodes enrôlées d'un utilisateur.

### Réinitialiser toute la MFA {#reset-all-mfa}

```
DELETE /api/v1/profile/{userId}/mfa
```

Supprime tous les identifiants MFA et définit `MfaEnabled=false`. L'utilisateur devra procéder à un nouvel enrôlement si la MFA est exigée.

### Supprimer un identifiant MFA précis {#remove-specific-mfa-credential}

```
DELETE /api/v1/profile/{userId}/mfa/{credentialId}
```

Supprime un identifiant MFA précis (par exemple, un authentificateur perdu). Si la dernière méthode principale est supprimée, la MFA est désactivée.

## Fournisseurs SSO {#sso-providers}

### Fournisseurs SAML {#saml-providers}

```
POST   /api/v1/saml/connections                    # Create
GET    /api/v1/saml/connections/{connectionId}     # Get one
PUT    /api/v1/saml/connections/{connectionId}     # Update (partial: only supplied fields change)
DELETE /api/v1/saml/connections/{connectionId}     # Delete
```

La création exige `connectionName`, `entityId` et **exactement un** des deux champs `metadataLocation` (une URL de métadonnées) ou `metadataXml` (métadonnées de l'IdP collées telles quelles, pour les IdP sans URL de métadonnées ; elles sont analysées pour validation et condensées à l'enregistrement). Optionnels : `nameIdFormat` (à omettre pour la valeur par défaut emailAddress, `"none"` pour omettre NameIDPolicy, ce qui est recommandé pour ADFS, ou une URN de format NameID), `signAuthnRequests`, `iconUrl`, `allowedDomains`, `disableJitProvisioning`, `organizationId`, `allowUnstatedAuthTime` (`false` par défaut, également accepté à la mise à jour, voir [un fournisseur qui ne dit pas quand il a authentifié l'utilisateur](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user)). Chaque connexion reçoit une paire de clés SP générée par le serveur ; elle n'est jamais renvoyée par l'API. Voir [SAML](saml) pour plus de détails.

`organizationId` limite la connexion à une seule [organisation](organizations) : elle n'est proposée que lorsque cette organisation est sélectionnée, ses `allowedDomains` ne sont comparés qu'au sein de celle-ci (et ne sont *pas* écrits dans l'index des domaines SSO du locataire), et toute personne qui se connecte par son intermédiaire en devient membre. Omis ou `null` = une connexion au niveau du locataire. Une organisation inexistante donne `400 unknown_organization`. À la modification, `null` (champ absent) laisse le périmètre inchangé, `""` ramène la connexion au niveau du locataire, et dans les deux sens l'index des domaines est réécrit en conséquence. Voir [Connexions limitées à une organisation](self-service-sso#organisation-scoped-connections).

### Fournisseurs OIDC {#oidc-providers}

```
POST   /api/v1/oidc/connections                    # Create
GET    /api/v1/oidc/connections/{connectionId}     # Get one
PUT    /api/v1/oidc/connections/{connectionId}     # Update allowUnstatedAuthTime
DELETE /api/v1/oidc/connections/{connectionId}     # Delete
```

La création exige `connectionName`, `metadataLocation`, `clientId`, `clientSecret`, `redirectUrl`. Optionnels : `iconUrl`, `allowedDomains`, `passthroughParams`, `organizationId` (même signification que pour une connexion SAML, ci-dessus), `allowUnstatedAuthTime` (`false` par défaut). Le secret client est protégé au repos et n'est jamais renvoyé. La route de mise à jour n'accepte que `allowUnstatedAuthTime` : un champ qu'elle ne connaît pas est ignoré, comme sur la route de mise à jour SAML, et un champ omis reste tel quel. Voir [Fédération OIDC](oidc-federation).

Une connexion SAML ou OIDC **au niveau du locataire** accepte aussi `registrationDomains`, une liste de domaines de messagerie : à l'inscription, une adresse dans l'un d'eux (ou dans un sous-domaine) est dirigée vers cette connexion avec `409 sso_required` et une `redirectUrl` qui porte l'adresse comme `loginHint`. Une politique comme `["acme.com", "acme.co.uk"]` devient ainsi de la configuration. Chaque entrée est rognée, mise en minuscules et dédoublonnée, et doit être un domaine nu (`400 invalid_domain`). Elle se définit à la création, se remplace à la mise à jour quand elle est donnée (l'omettre la laisse telle quelle) et se relit comme `registrationDomains`. La liste d'une connexion OIDC est fixée à sa création : sa route de mise à jour n'accepte que `allowUnstatedAuthTime`. Une connexion propre à une organisation ne peut pas en porter : `400 invalid_request`. À la différence de `allowedDomains`, elle ne refuse jamais une connexion par mot de passe ; voir [Domaines d'inscription](organizations#registration-domains).

### Domaines SSO {#sso-domains}

```
GET    /api/v1/sso/domains                 # List all
```

## Clients {#clients}

Gérez les clients OAuth à l'exécution. Toutes les routes exigent la politique `IdentityAdmin` (le scope d'administration).

```
GET    /api/v1/clients              # List all clients
GET    /api/v1/clients/{clientId}   # Get one client
POST   /api/v1/clients              # Create a client
PUT    /api/v1/clients/{clientId}   # Update a client
DELETE /api/v1/clients/{clientId}   # Delete a client
```

### Créer / modifier un client {#create--update-client}

```
POST /api/v1/clients
Content-Type: application/json

{
  "clientId": "my-app",
  "clientName": "My Application",
  "allowedGrantTypes": ["authorization_code"],
  "redirectUris": ["https://app.example.com/callback"],
  "allowedScopes": ["openid", "profile", "email"]
}
```

`POST` renvoie `409` si le client existe déjà. `PUT` modifie un client existant (`404` s'il est introuvable) ; à la modification, seuls les scopes nouvellement ajoutés sont contrôlés contre l'élévation de privilèges.

Remarques :

- **Les hachages de secret ne sont jamais renvoyés.** `clientSecretHashes` est retiré de chaque réponse (liste, lecture, création, modification). À la modification, omettre `clientSecretHashes` conserve le secret enregistré ; fournir de nouveaux hachages le remplace.
- **Le scope d'administration ne peut pas être accordé à un client.** Demander `AdminApi:Scope` (par défaut `authagonal-admin`) dans `allowedScopes` renvoie `403 forbidden_scope` : aucun client ne peut détenir le scope d'administration, faute de quoi un client `client_credentials` pourrait émettre des jetons d'administration indéfiniment.
- Ajouter des scopes que l'appelant n'est pas autorisé à accorder renvoie `403`.
- **`brandingSet`** nomme le [jeu de personnalisation](#branding-sets) que portent les pages de connexion du client. Avec `PUT`, l'omettre conserve la valeur enregistrée, et `null` ou `""` l'efface. Un nom qui ne désigne aucun jeu est refusé avec `400 invalid_request`. Cela n'est vérifié que lorsque la requête envoie le champ : un client dont le jeu a été supprimé peut donc encore être modifié. Un `PUT` qui renvoie l'enregistrement entier envoie aussi le champ.

## Scopes {#scopes}

Gérez les scopes OAuth personnalisés à l'exécution. Voir [Scopes OAuth](scopes) pour le modèle complet des scopes.

```
GET    /api/v1/scopes           # List all scopes
GET    /api/v1/scopes/{name}    # Get one scope
POST   /api/v1/scopes           # Create a scope
PUT    /api/v1/scopes/{name}    # Update a scope (only supplied fields change)
DELETE /api/v1/scopes/{name}    # Delete a scope
```

```
POST /api/v1/scopes
Content-Type: application/json

{
  "name": "billing.read",
  "displayName": "Billing, read-only",
  "description": "View invoices and payment history",
  "userClaims": ["billing_plan"]
}
```

Renvoie `201` à la création (`409` si le scope existe déjà), le JSON du scope à la lecture et à la modification, et `204` à la suppression.

## Jeux de personnalisation {#branding-sets}

Gérez les [jeux de personnalisation](branding#branding-sets) à l'exécution. Toutes les routes exigent la stratégie `IdentityAdmin`. Une modification apparaît sur la page de connexion suivante servie.

```
GET    /api/v1/branding-sets           # List all sets
GET    /api/v1/branding-sets/{name}    # Get one set
POST   /api/v1/branding-sets           # Create a set
PUT    /api/v1/branding-sets/{name}    # Replace a set's branding
DELETE /api/v1/branding-sets/{name}    # Delete a set
```

```
POST /api/v1/branding-sets
Content-Type: application/json

{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" }
}
```

Un jeu est renvoyé ainsi :

```json
{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" },
  "createdAt": "2026-01-15T09:30:00+00:00",
  "updatedAt": "2026-01-15T09:30:00+00:00"
}
```

| Route | Succès | Erreurs |
|---|---|---|
| `GET /` | `200` `{ "brandingSets": [ ... ] }` | |
| `GET /{name}` | `200`, le jeu | `404` |
| `POST /` | `201`, le jeu, avec un en-tête `Location` | `400 invalid_request`, `409 branding_set_exists` |
| `PUT /{name}` | `200`, le jeu | `404`, `400 invalid_request` |
| `DELETE /{name}` | `204` | `404` |

- `name` compte de 1 à 64 lettres ASCII, chiffres, `-`, `_` et `.`, commence par une lettre ou un chiffre, et est sensible à la casse.
- `branding` est un objet JSON de la [forme de `branding.json`](branding#options). `PUT` reçoit `{ "branding": { ... } }` et remplace le document entier.
- `branding` compte au plus 32 000 caractères de JSON. Plus long, il donne `400 invalid_request`, et `error_description` nomme la limite.
- `400 invalid_request` sanctionne un nom non valide, un `branding` qui n'est pas un objet, ou une clé connue avec une valeur d'un type incorrect, auquel cas `error_description` nomme la clé. Les autres clés sont conservées et n'ont aucun effet.
- Un jeu peut être supprimé alors que des clients le nomment. Leurs pages reviennent à la personnalisation du locataire.
- Un hôte qui n'enregistre aucun `IBrandingSetStore` répond `501 not_supported` sur les cinq routes, et refuse le `brandingSet` d'un client avec `400 invalid_request`.

## Applications de provisionnement {#provisioning-apps}

Gérez à l'exécution les cibles de provisionnement en aval. Toutes les routes exigent la politique `IdentityAdmin`.

```
GET    /api/v1/provisioning/apps               # List apps (also returns the configured limit)
POST   /api/v1/provisioning/apps               # Create an app
PUT    /api/v1/provisioning/apps/{appId}       # Update an app
DELETE /api/v1/provisioning/apps/{appId}       # Delete an app
POST   /api/v1/provisioning/apps/{appId}/test  # Send a test /try call to the app's callback
```

### Créer / modifier une application de provisionnement {#create--update-provisioning-app}

```
POST /api/v1/provisioning/apps
Content-Type: application/json

{
  "name": "Backend",
  "callbackUrl": "https://api.example.com/provisioning",
  "apiKey": "secret-api-key",
  "tryTimeoutSeconds": 30,
  "receiveGroups": false
}
```

- `name` et `callbackUrl` sont obligatoires ; `callbackUrl` doit être une URL `http(s)` absolue.
- `tryTimeoutSeconds` est ramené dans la plage 5 à 300.
- **La clé d'API n'est jamais renvoyée.** Les réponses exposent `hasApiKey` (un booléen) au lieu de la clé elle-même. À la modification, omettre `apiKey` la laisse inchangée, une chaîne vide l'efface, et une valeur la remplace.
- `receiveGroups` envoie à l'application les [rappels de groupes](provisioning#group-callbacks). Par défaut `false` ; une modification qui l'omet le laisse inchangé. Chaque application listée l'affiche.
- La création est soumise à un quota configurable par déploiement (`IProvisioningAppQuota`) ; le dépasser renvoie `400 provisioning_app_limit`. La réponse de liste inclut la `limit` en vigueur.

### Tester une application de provisionnement {#test-a-provisioning-app}

```
POST /api/v1/provisioning/apps/{appId}/test
```

Envoie un `POST {callbackUrl}/try` synthétique avec un exemple de contenu (et la clé d'API de l'application comme bearer token si elle est définie) et renvoie `{ success, statusCode, body }`, afin que vous puissiez vérifier la connectivité depuis l'interface d'administration.

## Rôles {#roles}

### Lister les rôles {#list-roles}

```
GET /api/v1/roles
```

### Obtenir un rôle {#get-role}

```
GET /api/v1/roles/{roleId}
```

### Créer un rôle {#create-role}

```
POST /api/v1/roles
Content-Type: application/json

{
  "name": "admin",
  "description": "Administrator role"
}
```

### Modifier un rôle {#update-role}

```
PUT /api/v1/roles/{roleId}
Content-Type: application/json

{
  "name": "admin",
  "description": "Updated description"
}
```

### Supprimer un rôle {#delete-role}

```
DELETE /api/v1/roles/{roleId}
```

### Attribuer un rôle à un utilisateur {#assign-role-to-user}

```
POST /api/v1/roles/assign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

L'attribution se fait par **nom de rôle**, et non par identifiant de rôle. Renvoie la liste des rôles mise à jour de l'utilisateur.

### Retirer un rôle à un utilisateur {#unassign-role-from-user}

```
POST /api/v1/roles/unassign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

### Obtenir les rôles d'un utilisateur {#get-users-roles}

```
GET /api/v1/roles/user/{userId}
```

### Utilisateurs ayant un rôle {#users-in-a-role}

```
GET /api/v1/roles/{roleName}/users?maxResults=200
```

L'inverse de l'opération précédente (qui détient ce rôle), obtenu à partir d'un index d'appartenance aux rôles plutôt qu'en
lisant chaque utilisateur. Renvoie `{ "roleName": "...", "members": [ { "userId", "email", "firstName",
"lastName", "roles" } ] }` ; chaque membre porte l'ensemble de ses rôles, car une console qui liste un
rôle veut presque toujours montrer ce que ses membres ont d'autre.

`404 role_not_found` pour un rôle qui n'existe pas, plutôt qu'une liste vide : « personne ne le détient »
et « vous avez mal orthographié le rôle » sont deux problèmes différents. `501 not_supported` si le store configuré
n'indexe pas l'appartenance aux rôles, pour la même raison : une liste de membres vide se lirait comme
« personne n'administre ceci ».

Les comptes écrits avant l'existence de l'index y restent invisibles jusqu'à leur réindexation
(`IUserStore.ReindexUserAsync`, qui crée ou met à jour les appartenances d'un utilisateur sans en retirer aucune).

## Organisations {#organizations}

Les organisations, leurs membres et leurs domaines de messagerie (voir [Organisations](organizations) pour leur signification). Les échecs sont `{ "error": "<code>", "error_description": "..." }` avec le statut `400` (entrée invalide), `404` (introuvable) ou `409` (conflit).

Les listes sont paginées avec `?cursor={cursor}&limit={limit}` : `limit` est borné à 1..200 (50 par défaut) et la réponse est `{ "items": [...], "nextCursor": "..." }`, `nextCursor` étant nul sur la dernière page. Renvoyez `nextCursor` tel quel ; un curseur que la liste n'a pas émis donne `400 invalid_cursor`.

Une organisation est `{ "id", "slug", "name", "brandingJson", "metadata", "enabled", "requireMembershipForTokens", "allowAutoMembership", "createdAt", "updatedAt", "domains", "signInRules" }`. `signInRules` est la [règle de connexion](#sign-in-rules) de l'organisation, `null` quand il n'y en a aucune ; elle ne change que par ces routes, jamais par une mise à jour. `domainsCheckedAt`, la dernière fois que la [revérification](organizations#re-checking-a-verified-domain) a interrogé ensemble les domaines sains qui n'ont pas de date propre, est omis tant que la revérification ne l'a pas renseigné ; une mise à jour ne peut pas le modifier. Un domaine dont la vérification n'a pas abouti lors de l'exécution qui l'a renseigné a un `lastConfirmedAt` propre quand la ligne de l'organisation avait de la place pour lui. `scim`, les [paramètres SCIM](#scim-settings) de l'organisation, est omis lorsqu'il n'y en a aucun, et ne change lui aussi que par ses propres routes.

### Lister les organisations {#list-organizations}

```
GET /api/v1/organizations?cursor={cursor}&limit={limit}
```

`200`, triées par identifiant. `400 invalid_cursor`.

### Créer une organisation {#create-organization}

```
POST /api/v1/organizations
Content-Type: application/json

{
  "slug": "acme",
  "name": "Acme Corp",
  "brandingJson": "{\"appName\":\"Acme\",\"primaryColor\":\"#1a56db\"}",
  "enabled": true,
  "requireMembershipForTokens": true,
  "allowAutoMembership": false,
  "metadata": { "plan": "enterprise" }
}
```

`slug` et `name` sont obligatoires ; le reste est facultatif et garde la valeur par défaut de l'organisation s'il est omis. `brandingJson` est une chaîne contenant un objet JSON. Renvoie `201` avec un en-tête `Location` et l'organisation ; son `id` est `org_` suivi de 32 chiffres hexadécimaux.

| Statut | `error` | Quand |
|---|---|---|
| 400 | `slug_required` | `slug` est absent ou vide |
| 400 | `slug_invalid` | `slug` n'est pas composé de 1 à 64 lettres minuscules, chiffres et tirets intérieurs |
| 400 | `name_required` | `name` est absent ou vide |
| 400 | `invalid_branding_json` | `brandingJson` n'est pas un objet JSON |
| 400 | `organization_too_large` | l'organisation, avec son branding et ses métadonnées, dépasse ce que contient le fournisseur de stockage ; rien n'est créé |
| 409 | `slug_taken` | une autre organisation a cette valeur comme slug ou comme identifiant, y compris lors d'une création concurrente |

### Obtenir une organisation {#get-organization}

```
GET /api/v1/organizations/{idOrSlug}
```

`200`, recherchée d'abord par identifiant puis par slug. `404 organization_not_found`.

### Mettre à jour une organisation {#update-organization}

```
PUT /api/v1/organizations/{id}
Content-Type: application/json

{ "name": "Acme Corporation", "enabled": true }
```

Tous les champs sont facultatifs et ne modifient qu'eux-mêmes : `name`, `brandingJson`, `enabled`, `requireMembershipForTokens`, `allowAutoMembership` et `metadata` (remplacé en entier ; `{}` supprime toutes les clés sauf `legacyOrganizationId`, que le backfill inscrit et qui survit à tout remplacement). `slug` n'est accepté que pour être refusé lorsqu'il diffère. Renvoie `200` avec l'organisation. `404 organization_not_found`, `400 slug_immutable`, `400 invalid_branding_json`, `400 organization_too_large` (l'organisation est laissée telle quelle).

### Supprimer une organisation {#delete-organization}

```
DELETE /api/v1/organizations/{id}
```

Supprime toutes les appartenances, puis l'organisation. La suppression d'une organisation supprime aussi ses groupes SCIM `organization:{orgId}` et révoque ses jetons SCIM limités à l'organisation. `204` ; `404 organization_not_found`.

### Lister les membres {#list-members}

```
GET /api/v1/organizations/{id}/members?cursor={cursor}&limit={limit}
```

Une page, triée par identifiant d'utilisateur, de `{ "organizationId", "userId", "email", "name", "status", "roles", "groupRoles", "scim", "createdAt", "updatedAt" }` ; `email` et `name` proviennent de l'enregistrement de l'utilisateur et sont nuls lorsqu'il n'existe plus. `roles` sont les rôles que définit cette API. `groupRoles` sont ceux que donnent les [groupes SCIM](scim#groups) du membre, omis lorsqu'il n'y en a pas. `scim` est `{ "userName", "refusedUserName", "externalId", "createdAccount", "roleNames", "turnedOff" }`, le nom que l'[annuaire](scim#members) de l'organisation donne au membre, omis lorsque SCIM n'a jamais lié l'appartenance. À l'intérieur, `userName`, `refusedUserName`, `externalId` et `roleNames` sont omis lorsqu'ils ne sont pas renseignés, et `turnedOff` lorsqu'il vaut false. `turnedOff` vaut true lorsque l'annuaire a envoyé `active: false` pour une personne qui n'a jamais été membre et qu'il n'aurait pas pu admettre. `404 organization_not_found`, `400 invalid_cursor`. Une appartenance [`removed`](organizations#granting-membership) n'est pas listée et ne peut pas être modifiée (`404 membership_not_found`). Ajouter la personne la remplace, et la [retirer](#remove-member) vide l'`organizationId` du compte lorsqu'il désigne cette organisation.

### Ajouter un membre {#add-member}

```
POST /api/v1/organizations/{id}/members
Content-Type: application/json

{ "userId": "user-id", "status": "active", "roles": ["Auditor"] }
```

Désigne un utilisateur existant par `userId` (vérifié en premier) ou par `email`. `status` vaut `invited`, `active` (par défaut) ou `suspended` ; `roles` est facultatif. Renvoie `201` avec un en-tête `Location` et l'appartenance. Un rôle est n'importe quel nom qu'utilise l'hôte, tel que `Member`, `Administrator` ou `AccountOwner` ; il parvient au claim `roles` du membre et satisfait le contrôle d'un scope soumis à des rôles sur `/connect/authorize` (voir [Scopes soumis à des rôles à l'autorisation](organizations#role-gated-scopes-at-authorize)).

| Statut | `error` | Quand |
|---|---|---|
| 404 | `organization_not_found` | cette organisation n'existe pas |
| 404 | `user_not_found` | ni `userId` ni `email` ne désignent un utilisateur |
| 409 | `membership_exists` | l'utilisateur est déjà membre |
| 409 | `membership_changed` | l'appartenance a changé ou a été supprimée pendant son écriture, et il n'y en a aucune ; envoyez-la de nouveau |
| 400 | `invalid_role` | un rôle commence par `tenant:` ou `platform:` |
| 400 | `invalid_status` | `status` n'est aucune des trois valeurs |

### Mettre à jour un membre {#update-member}

```
PUT /api/v1/organizations/{id}/members/{userId}
Content-Type: application/json

{ "status": "suspended", "roles": [] }
```

Les deux champs sont facultatifs. Renvoie `200` avec l'appartenance. `404 membership_not_found`, `400 invalid_status`, `400 invalid_role`, `409 membership_changed` (l'appartenance n'a cessé de changer pendant l'écriture de cette mise à jour ; envoyez-la de nouveau). Un changement des seuls rôles déclenche `organization.member.roles_changed`, et un changement de statut déclenche `organization.member.invited`, `organization.member.joined` ou `organization.member.suspended`, lorsque les événements sont activés.

### Retirer un membre {#remove-member}

```
DELETE /api/v1/organizations/{id}/members/{userId}
```

`204` ; `404 membership_not_found`. L'utilisateur est aussi retiré des groupes SCIM de l'organisation ; aucun [rappel de groupes](provisioning#group-callbacks) n'est envoyé.

### Ajouter un domaine {#add-domain}

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com" }
```

Revendique le domaine, non vérifié. Le domaine est d'abord mis en minuscules et ses espaces sont retirés, et il doit être un nom simple comme `acme.com`. Renvoie `201` avec un en-tête `Location` et `{ "domain", "verified", "verifiedAt", "createdAt", "lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt", "recordName", "recordValue" }` ; publiez un enregistrement TXT à `recordName` avec la valeur `recordValue` (voir [Vérification des domaines](organizations#domain-verification)).

Pour enregistrer le domaine comme vérifié aussitôt et sans preuve DNS (un hôte qui a sa propre preuve ou qui importe des domaines vérifiés depuis un autre système), ajoutez `"verified": true` :

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com", "verified": true }
```

`VerifiedAt` est renseigné sur-le-champ, pour une revendication nouvelle comme pour une revendication non vérifiée déjà présente, qui donnerait sinon `409 domain_exists` ; un domaine déjà vérifié est renvoyé tel quel. La réponse a la même forme `201`, avec `verified: true`. Le domaine d'une autre organisation reste en `409 domain_taken`, et sans l'indicateur une revendication reste non vérifiée. La ligne d'audit est `organization.domain_added` (nouvelle revendication) ou `organization.domain_verified` (revendication existante) ; son détail se termine par `proof=none`. Une revendication enregistrée ainsi ne conserve aucun jeton de vérification : son `recordValue` est donc une chaîne vide, et il n'y a aucun enregistrement à publier.

| Statut | `error` | Quand |
|---|---|---|
| 404 | `organization_not_found` | cette organisation n'existe pas |
| 400 | `domain_invalid` | ce n'est pas un nom de domaine simple |
| 409 | `domain_exists` | cette organisation le revendique déjà |
| 409 | `domain_taken` | une autre organisation le revendique, vérifié ou non |
| 400 | `organization_too_large` | l'organisation avec ce domaine dépasse ce que contient le fournisseur de stockage |

### Vérifier un domaine {#verify-domain}

```
POST /api/v1/organizations/{id}/domains/{domain}/verify
```

Interroge l'enregistrement TXT. Renvoie `200` avec le domaine (`verified: true`), y compris s'il était déjà vérifié ; un domaine caduc est interrogé de nouveau et la caducité levée. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`, `409 domain_taken`, et `409 verification_failed` lorsque l'enregistrement est absent ou incorrect ; son `error_description` donne le nom et la valeur à publier ainsi que ce qui a été trouvé. L'appel répond aussi `409 verification_failed` quand le jeton de la revendication n'est plus celui qui a été interrogé, par exemple quand le domaine a été retiré puis ajouté de nouveau entre-temps ; une organisation désactivée ou supprimée, ou un domaine retiré, pendant que `verify` travaillait, le restent.

### Retirer un domaine {#remove-domain}

```
DELETE /api/v1/organizations/{id}/domains/{domain}
```

`204`. Les membres ne sont pas touchés. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`.

### Lister les événements d'une organisation {#list-organization-events}

```
GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}
```

Les [événements d'organisation](organizations#organization-events) enregistrés de l'organisation, sous forme d'une page d'événements, **du plus récent au plus ancien** : l'inverse de l'ordre dans lequel ils ont été validés dans le store d'événements et remis, jamais ordonnés par `occurredAt` ni par `version`. Paginés comme [Lister les membres](#list-members) (`limit` est borné à 1..200, 50 par défaut ; la réponse est `{ "items": [...], "nextCursor": "..." }`, avec `nextCursor` null sur la dernière page) et derrière la même autorisation d'administration. Un élément est `{ "id", "type", "organizationId", "version", "occurredAt", "organization", "membership", "domain" }`, où `type` est l'un des dix types d'événements (`organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified`, `organization.domain.removed`) et `organization`, `membership` et `domain` sont renseignés comme le type l'indique. Les événements remis sont conservés pendant `OrganizationEventOptions.Retention` (30 jours par défaut) ; les non remis, jusqu'à ce qu'ils le soient. Une organisation supprimée répond toujours avec ses événements enregistrés, son événement `organization.deleted` en premier (le plus récent d'abord), jusqu'à leur purge (un événement remis part `Retention` après son `occurredAt`) ; `organization_not_found` n'est renvoyé que pour un identifiant sans organisation, sans curseur et sans événements. `organization`, `membership` et `domain` valent `null` là où le type n'en définit aucun, et ce sont les modèles stockés, en camelCase, tels que le puits de l'hôte les reçoit, non les corps de réponse de l'API d'administration : l'`organization` d'un événement porte `displayName` là où `GET /organizations/{id}` porte `name`, et un `domain` est `{ "domain", "verificationToken", "createdAt", "verifiedAt" }` là où celui de l'API d'administration est `{ "domain", "verified", "verifiedAt", "createdAt", "recordName", "recordValue" }`.

| Statut | `error` | Quand |
|---|---|---|
| 404 | `organization_not_found` | aucune organisation de ce genre, aucun curseur dans la requête et aucun événement enregistré pour l'identifiant |
| 404 | `organization_events_not_enabled` | les événements d'organisation ne sont pas activés : l'hôte n'a pas appelé `AddAuthagonalOrganizationEvents` |
| 400 | `invalid_cursor` | un curseur que la liste n'a pas émis |

### Règles de connexion {#sign-in-rules}

```
GET    /api/v1/organizations/{id}/sign-in-rules    # Show
PUT    /api/v1/organizations/{id}/sign-in-rules    # Set (replaces the whole rule)
DELETE /api/v1/organizations/{id}/sign-in-rules    # Clear
```

Quelles méthodes les membres d'une organisation peuvent utiliser, et depuis quels locataires Entra et domaines hébergés ; ce que fait une règle est décrit dans [Règles de connexion](organizations#sign-in-rules). Le corps de `PUT` et la réponse de `GET` et `PUT` :

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

`methods` énumère `password`, `passkey` et des identifiants de connexion (au niveau du locataire ou propres à l'organisation) ; `tenantPins` associe un identifiant de connexion de `methods` à ses identifiants de locataire Entra ; `hostedDomainPins` énumère des identifiants de connexion de `methods`. Les deux pins sont facultatifs et vides par défaut. `PUT` rogne chaque valeur, retire les répétitions et répond `200` avec la règle enregistrée. `GET` répond `404 sign_in_rules_not_found` tant que l'organisation n'en a pas (le `GET` de l'organisation elle-même affiche `signInRules` à `null`), et `DELETE` répond `204` et est idempotent. Chaque écriture est auditée comme `organization.sign_in_rules_set` ou `organization.sign_in_rules_cleared` et s'applique aussitôt sur l'instance qui l'a traitée.

| Statut | `error` | Quand |
|---|---|---|
| 404 | `organization_not_found` | aucune organisation de ce nom |
| 400 | `invalid_sign_in_rules` | `PUT` sans corps |
| 400 | `methods_required` | `methods` est vide |
| 400 | `unknown_method` | une méthode n'est ni `password`, ni `passkey`, ni une connexion que cette organisation peut utiliser |
| 400 | `invalid_pin` | un pin nomme une connexion absente de `methods` ou qui n'est pas OIDC |
| 400 | `sign_in_rules_too_large` | la règle dépasse 30 000 caractères de JSON |
| 400 | `invalid_tenant_id` | un identifiant de locataire est vide, ou une connexion de `tenantPins` n'en énumère aucun |

### Paramètres SCIM {#scim-settings}

```
GET    /api/v1/organizations/{id}/scim    # Show
PUT    /api/v1/organizations/{id}/scim    # Set (replaces all the settings)
DELETE /api/v1/organizations/{id}/scim    # Clear
```

Ce dont l'[annuaire SCIM](scim#organization-scoped-scim) d'une organisation a besoin : ses locataires chez des [émetteurs externes](scim#external-issuers) et ses noms de rôles. Le corps de `PUT` et la réponse de `GET` et `PUT` :

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Chaque propriété est facultative, et une propriété non définie est omise de la réponse. `issuer` est le `Name` d'un émetteur configuré. `DELETE` répond `204` et est idempotent. Une modification s'applique à la requête SCIM suivante sur chaque instance, et `PUT` et `DELETE` recalculent les rôles de groupe des membres. Les écritures sont journalisées dans l'audit sous `organization.scim_settings_set` et `organization.scim_settings_cleared`.

| Statut | `error` | Quand |
|---|---|---|
| 404 | `organization_not_found` | cette organisation n'existe pas |
| 404 | `scim_settings_not_found` | `GET`, et l'organisation n'a aucun paramètre |
| 400 | `invalid_scim_settings` | `PUT` n'a pas de corps, ou un nom vide dans `roleMap` ou `groupRoles` |
| 400 | `unknown_issuer` | `issuer` n'est pas un émetteur configuré |
| 400 | `invalid_tenant_id` | un `tenantId` est vide |
| 400 | `invalid_role` | un rôle est vide |
| 400 | `role_reserved` | un rôle commence par `tenant:` ou `platform:` |
| 400 | `scim_settings_too_large` | les paramètres occupent plus de 30 000 caractères de JSON |
| 409 | `scim_tenant_taken` | une autre organisation détient le locataire de cet émetteur (comparaison sans tenir compte de la casse) |

### Créer des organisations par backfill {#backfill-organizations}

```
POST /api/v1/organizations/backfill
Content-Type: application/json

{ "dryRun": true }
```

Crée des organisations et des appartenances à partir de l'ancien `OrganizationId` des utilisateurs. `dryRun` vaut true par défaut, avec ou sans corps, et rien n'est alors écrit. Renvoie `200` avec `{ "dryRun", "organizationsCreated", "membershipsCreated", "usersSkipped", "organizations": [ { "legacyValue", "slug", "users" } ], "truncated" }`. Voir [Backfill](organizations#backfill).

## Jetons SCIM {#scim-tokens}

### Générer un jeton {#generate-token}

```
POST /api/v1/scim/tokens
Content-Type: application/json

{
  "clientId": "client-id",
  "description": "Entra provisioning",
  "expiresInDays": 365
}
```

`description` et `expiresInDays` sont optionnels (omettez `expiresInDays` pour un jeton sans expiration). Renvoie le jeton brut une seule fois. Conservez-le en lieu sûr : il ne peut plus être récupéré.

`organizationId` est facultatif et étiquette chaque utilisateur créé par le jeton (voir [Organisations](organizations#membership-from-a-scim-token)). Il doit désigner une organisation existante : sinon le résultat est `400 unknown_organization`, et une valeur mal formée donne `400 invalid_request`.

`"organizationScoped": true` limite le jeton à cette organisation : voir [SCIM limité à une organisation](scim#organization-scoped-scim). Sans `organizationId`, la réponse est `400 invalid_request`.

### Lister les jetons {#list-tokens}

```
GET /api/v1/scim/tokens?clientId=client-id
```

Renvoie les métadonnées des jetons (identifiant, date de création) sans la valeur brute du jeton. Chaque jeton indique `organizationScoped`, `true` ou `false`.

### Révoquer un jeton {#revoke-token}

```
DELETE /api/v1/scim/tokens/{tokenId}?clientId=client-id
```

## Jetons {#tokens}

### Emprunter l'identité d'un utilisateur {#impersonate-user}

```
POST /api/v1/token?clientId=client-id&userId=user-id&scopes=openid%20profile
```

Émet des jetons (d'accès, de rafraîchissement et, lorsque `openid` est demandé, un id token) pour le compte d'un utilisateur sans exiger ses identifiants. Utile pour les tests et le support. Les paramètres sont passés dans la chaîne de requête.

| Paramètre de requête | Obligatoire | Description |
|---|---|---|
| `clientId` | Oui | Le client pour lequel les jetons sont émis. Les durées de vie des jetons proviennent de la configuration de ce client. |
| `userId` | Oui | L'utilisateur dont l'identité est empruntée. |
| `scopes` | Non | Liste de scopes **séparés par des espaces** (encodez les espaces dans l'URL). Prend par défaut les `AllowedScopes` du client lorsqu'il est omis. |

Restrictions :

- Les scopes sont limités aux `AllowedScopes` du client : demander un scope que le client ne pourrait pas demander lui-même renvoie `400 invalid_scope`.
- Le scope d'administration (`AdminApi:Scope`, par défaut `authagonal-admin`) **ne peut pas** être émis par cet endpoint ; le demander renvoie `403 forbidden_scope`. Cela empêche un jeton d'administration (éventuellement limité dans le temps) d'émettre un jeton d'accès ou de rafraîchissement d'administration de longue durée.
- Une requête dont l'organisation ne peut être déterminée renvoie `400 access_denied` ou `400 account_selection_required`.

La réponse est une réponse de jeton standard contenant `access_token`, `refresh_token`, un `id_token` optionnel, `expires_in` et le `scope` accordé (séparé par des espaces).

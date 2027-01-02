---
layout: default
title: API d'authentification
locale: fr
---

# API d'authentification

Ces endpoints font fonctionner la SPA de connexion. Ils utilisent l'authentification par cookie (`SameSite=Lax`, `HttpOnly`).

Si vous construisez une interface de connexion personnalisée, ce sont les endpoints sur lesquels vous devez vous appuyer.

## Endpoints {#endpoints}

### Connexion {#login}

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**Succès (200) :** définit un cookie d'authentification et renvoie :

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

`mfaAvailable` vaut `true` lorsque la `MfaPolicy` du client est `Enabled` mais que l'utilisateur ne s'est pas encore enrôlé (l'interface peut proposer la configuration) ; dans ce cas, un champ `clientId` est également inclus.

**MFA requise (200) :** si l'utilisateur est enrôlé dans la MFA, elle lui est **toujours** demandée, quelle que soit la `MfaPolicy` du client à l'origine de la requête (la MFA est une propriété de l'utilisateur et de la session, pas du client) :

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

Le client doit rediriger vers une page de vérification MFA et appeler `POST /api/auth/mfa/verify`.

**Configuration de la MFA requise (200) :** si `MfaPolicy` vaut `Required` et que l'utilisateur n'est enrôlé dans aucune MFA, ou, quelle que soit la politique, si la MFA est activée sur le compte et qu'il n'a aucun facteur confirmé :

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

Le client doit rediriger vers une page de configuration de la MFA. Le jeton de configuration authentifie l'utilisateur auprès des endpoints de configuration de la MFA via l'en-tête `X-MFA-Setup-Token`. Un jeton de configuration ne modifie plus les méthodes de connexion dès que le compte a un facteur : les appels de configuration et de confirmation répondent alors `403 mfa_required`.

**Réponses d'erreur :**

| `error` | Statut | Description |
|---|---|---|
| `invalid_credentials` | 401 | Adresse e-mail ou mot de passe incorrect. Délibérément identique pour les adresses inconnues (protection contre l'énumération). |
| `locked_out` | 423 | Trop de tentatives échouées. `retryAfter` (en secondes) est inclus. |
| `account_disabled` | 403 | Le compte est désactivé (signalé uniquement après un mot de passe correct) |
| `address_changed` | 403 | Un annuaire [a changé l'adresse du compte](scim#a-change-of-address) et personne n'a prouvé la nouvelle (signalé uniquement après un mot de passe correct). `message` dit de réinitialiser le mot de passe |
| `email_not_confirmed` | 403 | Adresse e-mail pas encore vérifiée (signalé uniquement après un mot de passe correct) |
| `password_change_required` | 403 | Le mot de passe était correct, mais l'utilisateur doit le changer avant d'obtenir une session (signalé uniquement après un mot de passe correct et une éventuelle étape MFA). Le corps contient `resetToken`, un jeton de réinitialisation à usage unique. Voir plus bas. |
| `sso_required` | 409 | Le domaine exige le SSO. `redirectUrl` pointe vers la connexion SSO. |
| `sign_in_method_not_allowed` | 403 | L'organisation de l'utilisateur n'autorise pas la connexion par mot de passe pour cet e-mail. La réponse inclut en plus `allowedMethods` (voir [Refus des règles de connexion](#sign-in-rule-refusals)). Contrôlé avant le mot de passe, il est donc aussi renvoyé pour un mauvais mot de passe. |
| `captcha_failed` | 400 | La vérification Turnstile a échoué (uniquement lorsque Turnstile est configuré ; les requêtes doivent alors comporter un champ `turnstileToken`) |
| `email_required` | 400 | Le champ e-mail est vide |
| `password_required` | 400 | Le champ mot de passe est vide |

**Changement de mot de passe requis (403) :** un utilisateur marqué comme devant changer son mot de passe (un utilisateur migré depuis une source Duende dont l'indicateur `ChangePassword` était positionné, voir [Migration](migration)) n'obtient aucune session lors d'une connexion par mot de passe. Une fois franchis le mot de passe et toute étape MFA que l'utilisateur possède ou doit configurer, la réponse est :

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` est émis comme le jeton d'un e-mail de mot de passe oublié : échangez-le sur `POST /api/auth/reset-password` en tant que `token`. L'interface de connexion par défaut envoie l'utilisateur vers `/reset-password?p={resetToken}&reason=password_change_required`, où la page de réinitialisation explique pourquoi il s'y trouve. Une réinitialisation réussie définit le nouveau mot de passe et lève l'obligation ; la connexion suivante est tout à fait ordinaire. La même réponse provient de `POST /api/auth/mfa/verify` (voir plus bas) et des confirmations de configuration du TOTP et de WebAuthn lorsqu'elles terminent une connexion par mot de passe. Les connexions SAML, OIDC et par passkey ne sont pas soumises à ce contrôle.

### Inscription {#register}

```
POST /api/auth/register
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Crée un compte utilisateur et envoie un e-mail de vérification. Renvoie `201 { "success": true, "userId": "..." }`. Champs facultatifs : `locale` (balise BCP-47 enregistrée sur l'utilisateur) et `customAttributes` (un dictionnaire de chaînes).

L'inscription est délibérément **neutre face à l'énumération** : si l'adresse e-mail est déjà enregistrée, la réponse est le même `201` neutre (avec un `userId` jetable), et le véritable titulaire reçoit à la place un e-mail l'invitant à se connecter ou à réinitialiser son mot de passe. L'inscription est aussi limitée en débit par adresse IP, avec `429 rate_limited` en cas de dépassement (fenêtre et plafond configurables via `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes`).

Une adresse e-mail soumise à la [règle de connexion](organizations#sign-in-rules) d'une organisation ou aux `registrationDomains` d'une connexion reçoit sa réponse avant que rien ne soit créé : `409 sso_required` avec une `redirectUrl` qui porte l'adresse comme `loginHint` quand la règle exclut le mot de passe et permet exactement une méthode externe, ou quand aucune règle ne vise l'adresse et qu'une connexion détient son domaine, et le `403` de [Refus des règles de connexion](#sign-in-rule-refusals) quand la règle exclut le mot de passe et permet soit aucune méthode externe, soit plusieurs. Il ne dépend que du domaine de l'adresse et ne révèle donc rien sur l'existence du compte.

### Confirmer l'adresse e-mail {#confirm-email}

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

Confirme l'adresse e-mail de l'utilisateur à l'aide du jeton contenu dans l'e-mail de vérification. `GET` correspond au lien cliquable de l'e-mail : il affiche une page à un clic et ne change rien. Le bouton de la page envoie le jeton par `POST`, et le navigateur est redirigé vers `/login?email_confirmed=1`. Un programme qui appelle `POST` reçoit du JSON (le jeton peut aussi être fourni dans un corps JSON sous la forme `{ "token": "..." }`) ; la réponse comporte un `appLink` facultatif (cible « continuer vers l'application »). Une confirmation qui achève la [réclamation d'un compte sans mot de passe](user-upgrade) mène à la place au choix d'un mot de passe : le navigateur est redirigé vers `/login/reset-password?p={token}`, et la réponse JSON porte l'adresse complète de cette page dans `setPasswordUrl` (`null` sinon). Sur un compte déjà confirmé, appuyer sur le bouton n'épuise pas le lien, sauf si cet appui achève la réclamation d'un compte sans mot de passe : jusqu'à ce que le lien expire, que l'adresse du compte change ou qu'autre chose change le tampon de sécurité du compte (une réinitialisation de mot de passe, par exemple), un nouvel appui accepte l'invitation ouverte à ce moment-là.

Lorsque l'inscription provenait d'une connexion, toutes les adresses `/login` vers lesquelles le navigateur est conduit la conservent : `continue_client` nomme le client et `returnUrl` contient la demande à laquelle revenir, chacun lorsque l'inscription en avait un. Un `returnUrl` de plus de 2048 caractères est omis. Cela couvre la redirection de succès, les redirections `error=` et le lien de connexion des réponses « expiré » et « déjà confirmé » de la page à un clic.

### Fournisseurs {#providers}

```
GET /api/auth/providers
```

Renvoie la liste des fournisseurs d'identité externes configurés (pour afficher les boutons SSO) :

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

Les connexions pour lesquelles `AllowedDomains` est configuré sont **exclues** : on y accède en saisissant d'abord l'adresse e-mail, via `/api/auth/sso-check`, plutôt que par un bouton. `turnstileSiteKey` est renseigné lorsque Cloudflare Turnstile est configuré (l'interface de connexion doit alors envoyer un `turnstileToken` avec les requêtes de connexion, d'inscription et de mot de passe).

### Déconnexion {#logout}

```
POST /api/auth/logout
```

Met fin à la session de l'appelant de la même manière que `/connect/endsession` : des jetons de déconnexion back-channel sont envoyés aux parties de confiance qui ont enregistré une URI, les octrois émis pour cette session sont révoqués et le cookie d'authentification est effacé. Exige l'authentification par cookie et une requête de même origine. Renvoie `200` :

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` liste les URL de déconnexion front-channel que l'appelant doit charger (dans des iframes masquées) pour achever la déconnexion dans le navigateur ; la liste est vide lorsqu'aucun client n'en a enregistré. Voir [Déconnexion front-channel](front-channel-logout).

Avec les sessions côté serveur, si la session ne peut pas être lue (une défaillance du stockage ou du chiffrement au repos), aucune déconnexion n'a lieu : la réponse est `503 temporarily_unavailable` avec `Retry-After: 30`, et le cookie est conservé. `/connect/endsession` et les endpoints de déconnexion SAML répondent de la même façon.

### Mot de passe oublié {#forgot-password}

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

Renvoie `200`, que le compte existe ou non (protection contre l'énumération), sauf si la requête est refusée : trop de requêtes depuis une même adresse (`429`), un contrôle anti-robot échoué là où il est configuré (`400`), ou la règle de connexion ci-dessous (`403`). Aucun de ces cas ne dépend du compte. Si l'utilisateur existe et a un mot de passe, ou si un annuaire [a changé l'adresse du compte](scim#a-change-of-address) et que personne ne l'a prouvée, ou si la [réclamation d'un compte sans mot de passe](user-upgrade) a été confirmée et qu'aucun mot de passe n'a été choisi, un e-mail de réinitialisation lui est envoyé. Rien n'est envoyé à un tel compte lorsqu'une réinitialisation de mot de passe [ne permet pas d'entrer](scim#how-the-person-gets-back-in).

Le paramètre de requête facultatif `returnUrl` (`POST /api/auth/forgot-password?returnUrl=...`) est la connexion que la personne est en train de quitter. L'interface de connexion par défaut l'envoie. Le lien de réinitialisation la reporte :

| Le `returnUrl` envoyé | Le lien de réinitialisation ajoute |
|---|---|
| Un chemin sur ce serveur, ou une URL absolue de l'origine de l'émetteur, de 2048 caractères au plus, sans `request_uri` (une demande poussée expire en quelques minutes) | `&returnUrl=...` |
| Tout autre qui nomme un `client_id` | `&continue_client=...` |
| Toute autre valeur, ou aucune | Rien |

Si la [règle de connexion](organizations#sign-in-rules) de l'organisation de l'adresse exclut le mot de passe, la demande est refusée avec le `403` de [Refus des règles de connexion](#sign-in-rule-refusals), et aucun e-mail n'est envoyé. Le refus porte sur le domaine et ne révèle donc toujours rien sur l'existence du compte.

### Réinitialiser le mot de passe {#reset-password}

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | Description |
|---|---|
| `weak_password` | Ne satisfait pas les exigences de robustesse |
| `invalid_token` | Le jeton est mal formé. Ou le jeton n'est plus valable. Cela comprend un compte désactivé, ainsi qu'un compte dont quelqu'un d'autre a changé le mot de passe, l'adresse ou les seconds facteurs pendant la réinitialisation : ce changement est conservé et il faut un nouveau lien. Un lien suivi pour un compte déjà désactivé n'est pas consommé : il fonctionne si le compte est réactivé pendant la durée de validité du lien. |
| `token_expired` | Le jeton a expiré (validité de 60 minutes par défaut, configurable via `Auth:PasswordResetExpiryMinutes`) |
| `concurrent_update` | Le compte n'a cessé de changer pendant l'écriture du mot de passe (`409`). Rien n'a été modifié et le lien reste utilisable. |
| `sign_in_method_not_allowed` | L'organisation de l'utilisateur enregistré n'autorise pas le mot de passe (`403`, avec `allowedMethods`). Contrôlé à l'utilisation du jeton, il couvre donc aussi un lien envoyé avant la règle, et le jeton n'est pas consommé. |
| `address_changed_contact_admin` | Le domaine de l'adresse est [routé vers une connexion](scim#how-the-person-gets-back-in), et le compte, dont [un annuaire a changé l'adresse](scim#a-change-of-address) sans que personne l'ait prouvée, a encore une authentification d'entreprise, une passkey ou un second facteur (`403`). Rien n'est retiré et le jeton n'est pas consommé. Seul un compte qui a encore l'un de ces trois éléments est refusé. Le lien d'une invitation renvoyée avant que le domaine ne soit routé fonctionne donc toujours, parce que le nouvel envoi de l'invitation les avait déjà tous retirés. |

Sur un compte dont [un annuaire a changé l'adresse](scim#a-change-of-address) sans que personne l'ait prouvée, seul un lien envoyé à la nouvelle adresse fonctionne ; tout autre jeton donne `invalid_token`. Son utilisation retire d'abord l'ancien mot de passe, les seconds facteurs, les passkeys, les authentifications d'entreprise et les sessions, puis définit le mot de passe et confirme l'adresse.

Une réinitialisation réussie efface aussi un indicateur `password_change_required` sur l'utilisateur.

Un lien envoyé par courriel, pour réinitialiser un mot de passe ou pour une invitation, n'est utilisable que tant que le compte conserve l'adresse à laquelle il a été envoyé : dès que l'adresse a changé, la réponse est `400 invalid_token`. Les liens envoyés par une version antérieure n'indiquent pas où ils sont allés et fonctionnent comme avant.

### Session {#session}

```
GET /api/auth/session
```

Renvoie les informations de la session en cours si l'utilisateur est authentifié :

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

Renvoie `401` en l'absence d'authentification.

### Applications {#apps}

```
GET /api/auth/apps
```

Renvoie les liens vers les applications du locataire pour le lanceur « retour à l'application » de la page de compte : les clients activés qui ont une URI d'accueil (`initiateLoginUri` est préférée à `clientUri`). Chaque entrée a la forme `{ clientId, clientName, homeUri, logoUri, isDefault }` ; exactement une application est marquée par défaut (le client signalé comme tel, ou le seul client doté d'une URI d'accueil). Exige l'authentification par cookie.

### Profil (libre-service) {#profile-self-service}

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

L'utilisateur authentifié lit et met à jour ses propres champs de profil non sensibles : `firstName`, `lastName`, `companyName`, `phone`, `locale`. Les champs null restent inchangés ; l'adresse e-mail, le mot de passe, les rôles, l'état d'activation et l'organisation ne sont **pas** modifiables ici. Les deux renvoient le profil `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`. `GET` renvoie aussi `accountExport` et `accountErasure`, qui indiquent si la page de compte propose l'export des données et la suppression du compte (voir [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)). Un `PATCH` qui croise une autre modification du compte est réappliqué par-dessus ; si le compte ne cesse de changer, la réponse est `409 concurrent_update` et rien n'est écrit. Un champ envoyé avec la valeur que le compte avait lorsque la requête l'a lu reste tel que cette autre modification l'a laissé.

### Sessions (libre-service) {#sessions-self-service}

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

Liste les sessions SSO de l'utilisateur authentifié et y met fin. Ces opérations nécessitent des sessions côté serveur, qui sont optionnelles : appelez `AddAuthagonalServerSideSessions(configuration)` après `AddAuthagonal` (Azure Table Storage, qui lit `Storage:ConnectionString` ou `Storage:TableServiceUri`), ou enregistrez vos propres `ITicketStore` et `IUserSessionRegistry`. Sans registre, `GET` renvoie une liste vide, `revoke-others` renvoie `{ "revoked": 0 }` et `DELETE` renvoie `404 not_supported`. Les routes `DELETE` et `POST` exigent une requête de même origine. Lorsqu'un navigateur dont le cookie désigne une session impossible à lire ou à décoder se connecte, cette session est supprimée : une copie de l'ancien cookie n'ouvre plus rien ensuite. La connexion ne lit pas l'ancienne session et attend au plus 2 secondes sa suppression. Elle réussit même si la suppression échoue ou prend plus de temps : un avertissement est journalisé, et l'ancien cookie ouvre l'ancienne session dès qu'elle peut être lue, jusqu'à son expiration. Si l'ancienne session appartenait à un autre utilisateur, son entrée reste dans la liste de cet utilisateur jusqu'à ce qu'elle expire ou soit révoquée. La suppression de l'ancienne session retire son entrée de la liste mais laisse ses autorisations : elles durent jusqu'à leur expiration, et `POST /revoke-others` ou le retrait du consentement de l'application y met fin. Une connexion par-dessus une session lisible la supprime aussi, et une suppression qui échoue fait échouer la connexion. Si elle est toujours en cours après 2 secondes, elle se poursuit et la connexion continue : tant qu'elle n'est pas terminée, l'ancien cookie ouvre encore l'ancienne session, et si elle échoue, il l'ouvre jusqu'à ce que la session expire ou soit révoquée.

`GET` renvoie les sessions, de l'activité la plus récente à la plus ancienne :

```json
{
  "sessions": [
    {
      "sessionId": "...",
      "current": true,
      "createdAt": "2026-10-01T02:11:40+00:00",
      "lastSeenAt": "2026-10-04T05:30:12+00:00",
      "expiresAt": "2026-10-08T02:11:40+00:00",
      "ip": "203.0.113.7",
      "userAgent": "Mozilla/5.0 ..."
    }
  ]
}
```

`DELETE` met fin à une session et renvoie `{ "revoked": 1 }`, ou `404 session_not_found`. `POST /revoke-others` met fin à toutes les sessions sauf celle de l'appelant et renvoie `{ "revoked": <count> }`. Les deux notifient aussi les parties de confiance de chaque session terminée (déconnexion back-channel et front-channel) et révoquent les octrois qui y sont liés : les jetons de rafraîchissement détenus sur cet appareil cessent donc de fonctionner. La page de compte de l'interface de connexion affiche cette liste lorsqu'un registre est enregistré.

`POST /revoke-others` met aussi fin aux appareils approuvés depuis ce navigateur par le [flux d'appareil](#device-authorization-rfc-8628). Un tel appareil porte le `sid` de ce navigateur, et ses octrois de rafraîchissement indiquent, d'une rotation à l'autre, qu'ils viennent du flux d'appareil ; ils sont révoqués, avec les jetons d'accès émis à partir d'eux. Un octroi de rafraîchissement de la session courante qui n'indique pas comment il a été émis, écrit par une version antérieure, est lui aussi terminé, car il peut appartenir à un appareil : une partie de confiance connectée depuis ce navigateur avant la mise à niveau se reconnecte. Aucune déconnexion back-channel n'est envoyée pour la session courante, et un appareil approuvé qui n'a pas encore reçu ses jetons les reçoit quand même.

Les autorisations (grants) sont rapprochées par le `sid` qu'elles portent. Celles d'une session dont le `sid` ne peut pas être connu (une entrée écrite par une version antérieure dont ce nœud ne peut pas lire le ticket, ou une connexion sans claim `sid`) sont conservées. Un registre personnalisé dont le `SessionId` n'est pas ce `sid` renseigne `SessionDescriptor.GrantSessionId`. La bibliothèque n'a aucune route d'administration qui mette fin à une seule session : un hôte qui le fait avec `IUserSessionRegistry.RevokeAsync` supprime ses autorisations avec `GrantRevocation.RevokeSessionGrantsAsync` et cette valeur.

### Vérification SSO {#sso-check}

```
GET /api/auth/sso-check?email=user@acme.com
```

Vérifie si le domaine de l'adresse e-mail exige le SSO :

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

Si le SSO n'est pas exigé :

```json
{
  "ssoRequired": false
}
```

### Méthodes de connexion {#sign-in-methods}

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

Anonyme comme le contrôle SSO et lue à partir du seul domaine de l'e-mail, elle ne dit donc jamais si un compte existe. Elle répond aux méthodes que la [règle de connexion](organizations#sign-in-rules) d'une organisation permet à cette adresse, pour que l'application de connexion n'affiche que celles-là, avec un avis que l'organisation limite la façon dont ses membres se connectent :

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` vaut `password`, `passkey`, `oidc` ou `saml` ; `id` vaut `password`, `passkey` ou l'identifiant de la connexion, et `name` le nom d'affichage de la connexion. Rien d'autre de la règle n'est renvoyé : ni identifiants de locataire, ni pins, ni organisation. Une adresse sans règle, une adresse mal formée et une adresse absente répondent `{ "restricted": false, "methods": [] }`, et l'application de connexion affiche toutes les méthodes comme avant. La consultation est une indication pour une interface de connexion. L'application de la règle n'en dépend pas, car chaque voie d'entrée interroge la règle elle-même.

### Refus des règles de connexion {#sign-in-rule-refusals}

Quand la [règle de connexion](organizations#sign-in-rules) d'une organisation refuse une connexion, la connexion par mot de passe, la fin de la connexion sans mot de passe, l'inscription, le mot de passe oublié et la réinitialisation du mot de passe répondent `403` :

```json
{
  "error": "sign_in_method_not_allowed",
  "error_description": "Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
  "allowedMethods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" },
    { "id": "password", "type": "password", "name": "Email and password" }
  ]
}
```

| `error` | Signification |
|---|---|
| `sign_in_method_not_allowed` | La méthode ne fait pas partie de celles que la règle permet. `error_description` nomme celles qui sont permises. |
| `sign_in_account_not_managed` | La connexion est permise, mais son jeton ne vient pas du locataire Entra épinglé (`tid`) ni du domaine hébergé (`hd`) de l'organisation, ou ne porte pas cette assertion. `error_description` nomme le compte à utiliser à la place. |

`allowedMethods` énumère ce que la règle permet, dans la forme de la consultation ci-dessus : d'abord les connexions, puis la passkey, puis le mot de passe. `error_description` est en anglais ; une interface de connexion devrait donc afficher sa propre traduction de `error`.

Le rappel OIDC et l'ACS SAML refusent par une redirection, avant la création d'un utilisateur, vers l'adresse de retour de la connexion elle-même. Dans le flux ordinaire, il s'agit de `/connect/authorize`, qui envoie à l'application de connexion `?error=<code>` sans la description : une interface de connexion propre doit donc afficher sa propre phrase pour le code. Une connexion lancée avec `idp_hint`, ou dirigée vers la connexion d'une organisation avant que quiconque se soit connecté, renvoie plutôt l'erreur à l'application, sur son `redirect_uri`.

Une authentification d'entreprise qu'un compte possède déjà, et qui ne prouve pas son [adresse changée](scim#a-change-of-address), revient de la même façon, avec `error=address_changed` : à l'application de connexion sous la forme `?error=address_changed`, ou à l'application sur son `redirect_uri`, avec une `error_description`. Lorsqu'une réinitialisation de mot de passe [ne permet pas d'entrer](scim#how-the-person-gets-back-in), le code est `address_changed_contact_admin` aux deux endroits.

Une session existante est contrôlée de nouveau selon la règle. Sur `/connect/authorize`, une session dont la méthode n'est plus permise est déconnectée et envoyée se connecter (`login_required` avec `prompt=none`), et un refresh est refusé avec `invalid_grant` en conservant l'autorisation, la session revient donc quand la règle autorise de nouveau la méthode de la session. Un jeton émis par `POST /api/v1/token` est exempté. Voir [Une session est contrôlée de nouveau](organizations#a-session-is-checked-again).

### Politique de mot de passe {#password-policy}

```
GET /api/auth/password-policy
```

Renvoie les exigences de mot de passe du serveur (configurées via `PasswordPolicy` dans les paramètres) :

```json
{
  "rules": [
    { "rule": "minLength", "value": 8, "label": "At least 8 characters" },
    { "rule": "uppercase", "value": null, "label": "Uppercase letter" },
    { "rule": "lowercase", "value": null, "label": "Lowercase letter" },
    { "rule": "digit", "value": null, "label": "Number" },
    { "rule": "specialChar", "value": null, "label": "Special character" }
  ]
}
```

L'interface de connexion par défaut interroge cet endpoint sur la page de réinitialisation du mot de passe pour afficher dynamiquement les exigences.

## Exigences de mot de passe par défaut {#default-password-requirements}

Avec la configuration par défaut, les mots de passe doivent satisfaire toutes ces conditions :

- Au moins 8 caractères
- Au moins une lettre majuscule
- Au moins une lettre minuscule
- Au moins un chiffre
- Au moins un caractère non alphanumérique
- Au moins 2 caractères distincts

Ces exigences peuvent être personnalisées via la section de configuration `PasswordPolicy` ; voir [Configuration](configuration).

## Endpoints MFA {#mfa-endpoints}

### Vérification MFA {#mfa-verify}

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

Vérifie un défi MFA. En cas de succès, définit le cookie d'authentification et renvoie les informations de l'utilisateur. Si le défi provient d'une connexion par mot de passe d'un utilisateur marqué comme devant changer son mot de passe, un code correct reçoit à la place la réponse `403 password_change_required` avec un `resetToken` (le défi est consommé et aucun cookie n'est défini ; voir [Connexion](#login)). Un compte désactivé depuis la première étape de la connexion reçoit `403 account_disabled`, avant qu'aucun code ne soit vérifié ou consommé.

**Méthodes :**

| `method` | Champs requis | Description |
|---|---|---|
| `totp` | `code` (6 chiffres) | Mot de passe à usage unique basé sur le temps, issu d'une application d'authentification |
| `webauthn` | `assertion` (chaîne JSON) | Réponse d'assertion WebAuthn issue de `navigator.credentials.get()` |
| `recovery` | `code` (`XXXX-XXXX`) | Code de récupération à usage unique (consommé à l'utilisation) |

**Sémantique des nouvelles tentatives :** un code erroné ne **consomme pas** le défi : le code est validé d'abord et le défi n'est consommé qu'en cas de succès, de sorte que l'utilisateur peut réessayer avec le même `challengeId` après une faute de frappe (`401 invalid_code` / `assertion_failed`). Chaque défi tolère **5 tentatives échouées** ; le 5e échec le consomme et renvoie `401 too_many_attempts`, ce qui impose une nouvelle connexion (cela limite une attaque par force brute sur le TOTP à 5 essais par défi). Les défis expirent aussi (5 minutes par défaut, `Auth:MfaChallengeExpiryMinutes`) ; un `challengeId` expiré, inconnu ou déjà consommé renvoie `invalid_challenge`. Les codes TOTP sont en outre protégés contre le rejeu : un code issu d'un intervalle de temps déjà utilisé est rejeté.

Les facteurs erronés comptent pour le même verrouillage de compte que les mots de passe erronés (`Auth:MaxFailedAttempts`), et un compte verrouillé est refusé ici avec `423 locked_out`. Pour un compte doté d'un second facteur, l'étape du mot de passe laisse le compteur tel quel ; il est remis à zéro lorsque la connexion est terminée.

### Modifier les facteurs {#changing-factors}

Lorsqu'un second facteur est actif sur le compte, `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` et `DELETE credentials/{credentialId}` exigent une session ayant effectué une authentification multifacteur et renvoient sinon `403` :

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

Le premier facteur peut être enrôlé depuis une session ouverte avec le seul mot de passe. Le tampon de sécurité est renouvelé avant que le facteur ne devienne actif, ce qui met fin aux autres sessions, et la session en cours est réémise. Ces points de terminaison répondent `401` à une session émise sous un tampon antérieur. Un jeton de configuration émis sous un tampon antérieur reçoit `401` tant que le compte n'a aucun second facteur actif, et `403` `mfa_required` dès qu'il en a un. `/api/auth/mfa/verify` répond `invalid_challenge` à un défi émis sous un tampon antérieur. Un lien de vérification d'e-mail envoyé avant l'enrôlement cesse aussi de fonctionner. Un utilisateur qui a un mot de passe confirme l'adresse par une réinitialisation du mot de passe ; pour un compte qui n'en a pas, un administrateur envoie un nouvel e-mail de vérification (`POST /api/v1/profile/{userId}/send-verification-email`, voir l'[API d'administration](admin-api#send-verification-email)).

### État de la MFA {#mfa-status}

```
GET /api/auth/mfa/status
```

Renvoie les méthodes MFA auxquelles l'utilisateur est enrôlé. Exige l'authentification par cookie ou l'en-tête `X-MFA-Setup-Token`.

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

`offered` vaut `false` lorsque la `MfaPolicy` de chaque client est `Disabled`, c'est-à-dire que la MFA est désactivée pour le locataire : l'interface de configuration peut alors se masquer. Les entrées de codes de récupération portent en plus `isConsumed`.

### Configuration du TOTP {#totp-setup}

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

Lorsque la confirmation est la dernière étape d'une connexion par mot de passe d'un utilisateur marqué comme devant changer son mot de passe (elle a été faite avec un jeton de configuration), l'enrôlement est conservé, le jeton de configuration est consommé, et la réponse est `403 password_change_required` avec un `resetToken` (voir [Connexion](#login)). La confirmation WebAuthn ci-dessous fait de même.

Avec un jeton de configuration, la confirmation achève une connexion ; un compte verrouillé est donc refusé avec `423 locked_out`, comme le refuse `/api/auth/mfa/verify`. Cela vaut aussi pour la confirmation WebAuthn ci-dessous.

Confirmer un premier facteur active aussi l'authentification multifacteur pour le compte. Lorsque cela ne peut pas être écrit parce que le compte ne cesse de changer, le facteur est de nouveau retiré et la réponse est `409 concurrent_update` : rien n'a été enrôlé. Recommencez la configuration depuis la même session, ou avec le même jeton de configuration, qui expire au moment où il aurait expiré ; si quelqu'un d'autre a entre-temps mis fin aux sessions du compte, reconnectez-vous. Cela vaut aussi pour la confirmation WebAuthn ci-dessous.

### Configuration de WebAuthn / des passkeys {#webauthn--passkey-setup}

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

L'enrôlement d'une passkey exige d'abord un **identifiant TOTP confirmé** (`400 totp_required_first`) : les passkeys sont une commodité propre à un appareil, superposée à un facteur de base portable, de sorte qu'un compte ne peut jamais se retrouver uniquement protégé par passkey et lié à un appareil. Les utilisateurs dont le domaine de messagerie est routé vers le SSO ne peuvent pas enrôler de passkey locale (`400 sso_managed`), car elle contournerait l'IdP du locataire. Un identifiant de credential déjà enregistré pour **n'importe quel** compte, y compris celui de l'utilisateur qui s'enrôle, est rejeté avec `409 credential_already_registered`, car un doublon réinitialiserait le compteur de signatures de ce credential et ferait partager une même entrée de recherche à deux lignes.

### Codes de récupération {#recovery-codes}

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

Génère 10 codes de récupération à usage unique. Exige qu'au moins une méthode principale (TOTP ou WebAuthn) soit enrôlée. Une régénération remplace tous les codes de récupération existants.

### Supprimer un identifiant MFA {#remove-mfa-credential}

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

Supprime un identifiant MFA précis. Si la dernière méthode principale est supprimée, la MFA est désactivée pour l'utilisateur. Exige une véritable session par cookie : un jeton de configuration est rejeté avec `403 session_required` (les jetons de configuration n'existent que pour ajouter un premier facteur, jamais pour affaiblir la MFA).

### Connexion par passkey sans mot de passe {#passwordless-passkey-login}

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

Connexion par credential découvrable (passkey résidente) sans contexte utilisateur préalable : `begin` émet un défi d'assertion avec une liste `allowCredentials` vide, et `complete` résout l'utilisateur **à partir de** la passkey choisie, vérifie l'assertion et le connecte (la session porte le marqueur MFA, une passkey étant une authentification forte résistante à l'hameçonnage). Comme aucun utilisateur n'a été identifié avant la cérémonie, l'étape 6 du §7.2 de WebAuthn rend ici obligatoire le user handle de l'authentificateur : une assertion qui n'en comporte pas est refusée avec `401 user_handle_required`, et une assertion qui désigne un autre compte que le propriétaire du credential l'est avec `401 credential_not_found`. Si le domaine de messagerie de l'utilisateur résolu est routé vers le SSO, la connexion est refusée avec `409 sso_required` + `redirectUrl`, afin qu'une passkey locale ne puisse pas contourner un IdP imposé.

Si la [règle de connexion](organizations#sign-in-rules) de l'organisation de l'utilisateur exclut la passkey, `complete` est refusé avec le `403` de [Refus des règles de connexion](#sign-in-rule-refusals), après le contrôle `sso_required`. Une connexion par passkey compte comme `passkey`.

Tant qu'un [changement d'adresse](scim#a-change-of-address) fait par un annuaire n'est pas prouvé, une passkey qui passe ces contrôles reçoit la réponse `403 address_changed`, ou `403 address_changed_contact_admin` lorsqu'une [règle de connexion](organizations#sign-in-rules) exclut le mot de passe.

## Autorisation d'appareil (RFC 8628) {#device-authorization-rfc-8628}

### Demander un code d'appareil {#request-device-code}

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

Renvoie un code d'appareil, un code utilisateur et une URI de vérification :

```json
{
  "device_code": "abc123...",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://auth.example.com/device",
  "verification_uri_complete": "https://auth.example.com/device?user_code=ABCD-EFGH",
  "expires_in": 300,
  "interval": 5
}
```

Lorsque le client nomme un [jeu de personnalisation](branding#branding-sets), `verification_uri_complete` se termine en plus par `&client_id=...`, afin que les pages de connexion puissent porter ce jeu. `GET /device` transmet `user_code` et `client_id` à la page `/device` de l'application de connexion. `verification_uri` ne porte jamais de client.

`expires_in` provient de la `DeviceCodeLifetimeSeconds` du client (300 par défaut). L'appareil affiche `verification_uri` et `user_code` à l'utilisateur, puis interroge l'endpoint de jeton avec `device_code`, sans descendre sous `interval` secondes entre deux appels, faute de quoi l'endpoint de jeton répond `slow_down` (RFC 8628 §3.5). Tant que l'utilisateur n'a pas approuvé, l'endpoint de jeton renvoie `authorization_pending`. L'utilisateur se rend sur l'URI de vérification, se connecte et saisit le code utilisateur pour approuver.

### Afficher la requête avant l'approbation {#show-the-request-before-approving}

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

Exige l'authentification par cookie. Décrit ce que le code accorderait, afin que l'écran d'approbation puisse montrer à l'utilisateur quelle application le demande avant qu'il n'approuve (un flux d'appareil lancé par un attaquant et approuvé sur une invite opaque est le schéma de consentement illicite contre lequel met en garde le §5.4 de la RFC 8628) :

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` correspond à ce qui serait effectivement accordé, après le contrôle par rôle de l'utilisateur sur les scopes soumis à des rôles, et non à la requête brute. Erreurs : `401 not_authenticated`, `400 user_code_required`, `400 invalid_user_code` (inconnu, consommé ou expiré), `400 expired`. Il partage le compartiment de limitation de débit de l'approbation (ci-dessous).

### Approuver un appareil {#approve-device}

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

Exige l'authentification par cookie et une requête de même origine. `scopes` est facultatif (séparés par des espaces) : il ne peut que restreindre ce à quoi l'utilisateur a droit, jamais l'élargir, et l'omettre accorde tout ce à quoi il a droit. Approuve le code d'appareil pour l'utilisateur courant et renvoie `200 { "approved": true }`. L'appareil peut ensuite échanger le code d'appareil contre des jetons auprès de l'endpoint de jeton avec le type d'octroi `urn:ietf:params:oauth:grant-type:device_code`.

Le code soumis est normalisé selon le §6.1 de la RFC 8628 avant la recherche : il est mis en majuscules et tout caractère hors de l'alphabet de 31 caractères des codes est supprimé. `ABCD-EFGH`, `abcd-efgh`, `ABCDEFGH`, `ABCD EFGH` et un copier-coller qui a transformé le tiret en tiret cadratin désignent tous le même code. Le tiret n'existe que pour faciliter la lecture à voix haute.

| Statut | `error` | Signification |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | Comme pour `info` |
| 401 | `not_authenticated` | Le tampon de sécurité du compte a changé depuis l'ouverture de cette session, ou l'utilisateur est désactivé ou supprimé. La session est fermée |
| 400 | `invalid_scope` | `scopes` a été fourni, mais aucun de ses éléments n'est un scope auquel l'utilisateur a droit |
| 403 | `access_denied` | L'utilisateur n'a droit à aucun des scopes demandés (`Scope.AllowedRoles`) |
| 403 | `mfa_enrolment_required` | La politique MFA effective du client est `Required` et l'utilisateur n'a pas de second facteur ; enrôlez-vous, puis approuvez à nouveau |

La saisie est limitée à dix tentatives par minute et par sujet (RFC 8628 §5.1), partagées entre `info`, `approve` et `deny` ; la onzième renvoie `429`. Avec le limiteur de débit en processus par défaut, ce compteur est propre à chaque nœud : un déploiement à plusieurs réplicas devrait donc aussi appliquer la limite en périphérie.

### Refuser un appareil {#deny-device}

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

Exige l'authentification par cookie et une requête de même origine. Enregistre le refus de l'utilisateur et renvoie `200 { "success": true }`. La prochaine interrogation de l'endpoint de jeton par l'appareil obtient `access_denied` (RFC 8628 §3.5) au lieu de `authorization_pending`, jusqu'à l'expiration du code. Mêmes erreurs et même compartiment de limitation de débit que `info`.

## Introspection de jetons (RFC 7662) {#token-introspection-rfc-7662}

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

Ou avec des identifiants encodés dans le formulaire :

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

Renvoie les métadonnées du jeton :

```json
{
  "active": true,
  "sub": "user-id",
  "client_id": "my-app",
  "scope": "openid profile",
  "iss": "https://auth.example.com",
  "exp": 1234567890,
  "iat": 1234567890,
  "token_type": "Bearer"
}
```

Les jetons inactifs ou invalides renvoient `{ "active": false }`. Prend en charge à la fois les jetons d'accès JWT et les jetons de rafraîchissement opaques.

Lorsqu'un annuaire a donné une autre adresse e-mail au compte du jeton, la réponse est `{ "active": false }` jusqu'à ce que la nouvelle adresse soit prouvée, et elle le reste ensuite pour un jeton antérieur à la preuve (voir [Un changement d'adresse](scim#a-change-of-address)).

Un serveur qui n'a lu aucune clé de signature ne peut pas juger un JWT et répond `503` `temporarily_unavailable` avec `Retry-After: 30`, et non `{ "active": false }` ; un jeton de rafraîchissement, qui n'a pas besoin de clé, est toujours inspecté.

Un stockage qui ne peut pas être lu pendant que le jeton est jugé fait échouer la requête avec `500` `server_error`, de sorte que `{ "active": false }` n'est jamais la réponse pour un jeton que personne n'a pu vérifier. Redemandez.

## Endpoints de consentement {#consent-endpoints}

### Informations de consentement {#consent-info}

```
GET /consent/info?client_id=my-app
```

Exige l'authentification par cookie. Renvoie les détails du client et les scopes demandés pour la page de consentement. Les scopes ne proviennent pas de la chaîne de requête : il s'agit de l'offre que l'endpoint d'autorisation a enregistrée pour cet utilisateur et ce client (après filtrage selon les droits liés aux rôles), de sorte qu'un lien forgé ne peut pas placer le nom d'un client de confiance au-dessus d'une liste de permissions choisie par l'appelant.

```json
{
  "clientId": "my-app",
  "clientName": "My Application",
  "description": null,
  "clientUri": null,
  "logoUri": null,
  "scopes": ["openid", "profile", "email"],
  "scopeDetails": [
    { "name": "openid", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "profile", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "email", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null }
  ]
}
```

`scopeDetails` est parallèle à `scopes` (même ordre, une entrée par scope) : une application de connexion qui ne lit que `scopes` continue donc de fonctionner. Chaque entrée porte la présentation enregistrée pour ce scope :

| Champ | Signification |
|---|---|
| `name` | Le nom du scope, comme dans `scopes`. |
| `displayName` | Le nom d'affichage enregistré, ou `null` lorsque le scope n'est pas enregistré. |
| `description` | La description enregistrée, ou `null`. |
| `emphasize` | `true` lorsque le scope est enregistré comme lourd de conséquences, de sorte que l'écran peut attirer l'attention sur lui. Vaut `false` par défaut. |
| `required` | `true` lorsque le scope est enregistré comme impossible à refuser : l'écran l'affiche coché et verrouillé. Vaut `false` par défaut. |
| `group` | L'intitulé sous lequel ranger le scope, ou `null` pour l'afficher seul. |

Un scope non enregistré donne `null` pour `displayName`, `description` et `group`, et `false` pour les deux indicateurs ; l'application de connexion se rabat alors sur sa propre formulation. Voir [Scopes](scopes) pour enregistrer la formulation.

Erreurs :

| Statut | Corps | Quand |
|---|---|---|
| `401` | aucun | Aucun utilisateur connecté. |
| `404` | `{ "error": "client_not_found" }` | `client_id` inconnu. |
| `400` | `{ "error": "no_pending_consent_request" }` | Il n'existe aucune offre de consentement en cours pour cet utilisateur et ce client (aucune n'a été enregistrée, ou elle a expiré). |

### Soumettre le consentement {#submit-consent}

```
POST /consent
Content-Type: application/json

{
  "clientId": "my-app",
  "decision": "allow",
  "scopes": ["openid", "profile", "email"],
  "returnUrl": "/connect/authorize?..."
}
```

Enregistre la décision de consentement de l'utilisateur (exige l'authentification par cookie) et renvoie `{ "redirect": "..." }`, vers lequel la SPA doit naviguer. En cas d'acceptation, les scopes accordés sont enregistrés (filtrés selon les `AllowedScopes` du client : un corps falsifié ne peut pas enregistrer des scopes que le client n'aurait pas pu demander) et la redirection renvoie vers le flux d'autorisation. Avec `"decision": "deny"`, la redirection pointe vers la `redirect_uri` du client avec une erreur `access_denied`. Une requête poussée (`request_uri`) reçoit la même réponse, à la `redirect_uri` et avec le `state` qui ont été poussés. La page peut suivre cette réponse telle quelle : le serveur n'y place qu'une `redirect_uri` enregistrée par le client, ou `/`. Une page de consentement à vous ne doit pas la restreindre aux URL d'accueil des applications, comme le fait `resolveRedirect`, car un tel client n'a pas forcément d'URL d'accueil et peut être en loopback ou sur un schéma personnalisé ; ne refusez que les schémas qui exécutent du script (`javascript:`, `data:`, `vbscript:`, `blob:`).

Une session dont le compte a changé de tampon de sécurité, ou dont l'utilisateur est désactivé ou supprimé, n'enregistre rien : elle est fermée et reçoit `401`.

### Lister les octrois {#list-grants}

```
GET /consent/grants
```

Renvoie toutes les applications que l'utilisateur a autorisées :

```json
[
  {
    "clientId": "my-app",
    "clientName": "My Application",
    "scopes": ["openid", "profile", "email"],
    "consentedAt": "2026-04-09T12:00:00Z"
  }
]
```

### Révoquer un octroi {#revoke-grant}

```
DELETE /consent/grants/{clientId}
```

Révoque le consentement accordé à une application précise. L'utilisateur sera invité à consentir de nouveau lors de sa prochaine connexion.

## Découverte et clés de signature (JWKS) {#discovery-and-signing-keys-jwks}

Les deux sont publics et anonymes. C'est ce qu'utilise un serveur de ressources pour valider les jetons émis par ce serveur.

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- Les deux chemins de métadonnées renvoient le même document de découverte ; son `jwks_uri` est `{issuer}/.well-known/openid-configuration/jwks`.
- Le JWKS liste toutes les clés de signature non expirées (`kty`, `use`, `kid`, `alg`, ainsi que `crv`/`x`/`y` pour les clés EC). La rotation publie la clé suivante plusieurs jours à l'avance : une copie en cache ne manque donc jamais la clé avec laquelle un jeton a été signé.
- Les réponses portent `Cache-Control: public, max-age=3600`.
- La signature se fait uniquement en ES256 ; la découverte annonce `id_token_signing_alg_values_supported: ["ES256"]`.
- L'émetteur provient de `ITenantContext` et les clés de `IKeyManager` : un hôte multi-locataire doté d'un gestionnaire de clés par locataire sert donc des clés par locataire.
- Un nœud qui n'a lu aucune clé de signature répond à la demande du JWKS par `503` `temporarily_unavailable` avec `Retry-After: 30`, et non par un jeu de clés vide.

## Comportement de l'endpoint d'autorisation {#authorization-endpoint-behaviour}

`GET /connect/authorize` est le point d'entrée du flux par code d'autorisation. Deux comportements comptent pour quiconque construit un client ou une interface de connexion qui s'appuie dessus.

### Émetteur dans la réponse (RFC 9207) {#issuer-in-the-response-rfc-9207}

Chaque redirection vers la `redirect_uri` du client porte un paramètre de requête `iss` contenant l'émetteur, en cas de succès (à côté de `code` et `state`) comme en cas d'erreur (à côté de `error`, `error_description` et `state`). Il en va de même pour la redirection d'erreur lorsqu'un utilisateur refuse son consentement sur `/consent`. Le document de découverte l'annonce avec `authorization_response_iss_parameter_supported: true`. Un client qui dialogue avec plusieurs serveurs d'autorisation devrait comparer `iss` à l'émetteur auprès duquel il a lancé le flux, ce qui déjoue l'attaque par confusion (mix-up) ; les clients qui ignorent ce paramètre ne sont pas affectés. Les erreurs survenant avant qu'une `redirect_uri` de confiance soit connue (`client_id` inconnu, URI de redirection non enregistrée) sont renvoyées sous forme de corps d'erreur JSON, et non de redirection : elles ne portent donc pas de `iss`.

### `prompt` et `max_age` {#prompt-and-max_age}

| Requête | Comportement |
|---|---|
| `prompt=login` | Une session existante est fermée et l'utilisateur est envoyé vers `/login` pour s'authentifier de nouveau. La valeur `login` est retirée de `returnUrl`, afin que la nouvelle connexion ne soit pas contrainte de se réauthentifier en boucle ; `consent` reste et est demandé après la connexion. Pour une [requête poussée](par), le prompt est transporté par le contenu stocké, et la boucle est rompue en exigeant que l'`auth_time` de la session soit égal ou postérieur au moment où la requête a été poussée (pour une connexion passant par un fournisseur d'identité, le moment où cette connexion s'est terminée ici) |
| `prompt=select_account` | Traité comme `prompt=login` : le serveur conserve une session par navigateur, le choix du compte se fait donc sur l'écran de connexion |
| `prompt=create` | Un utilisateur non authentifié est envoyé vers `/login/register` au lieu du formulaire de connexion. Une session existante poursuit simplement |
| `prompt=consent` | L'écran de consentement est affiché même si un octroi enregistré satisferait la requête, une fois par requête (le marqueur de satisfaction est à usage unique) |
| `prompt=none` | Aucune interface n'est jamais affichée. Le serveur répond par une redirection portant `login_required` (pas de session), `interaction_required` (renforcement ou enrôlement MFA nécessaire) ou `consent_required` (consentement nécessaire) |
| `max_age=N` | Si l'`auth_time` de la session remonte à plus de `N` secondes, est absent, ou [n'a pas été indiqué](#a-provider-that-does-not-say-when-it-authenticated-the-user) par le fournisseur d'identité qui a ouvert la session, l'utilisateur est réauthentifié exactement comme pour `prompt=login`. `max_age=0` réauthentifie toujours. Lorsque l'utilisateur est envoyé se connecter, `max_age` est retiré de `returnUrl`, afin que la connexion qui suit ne soit pas demandée deux fois |

`prompt=none` combiné à toute autre valeur est rejeté avec `invalid_request`, de même que toute valeur autre que `none`, `login`, `consent`, `select_account` et `create`. L'hôte intégrable `Authagonal.Protocol` traite `prompt=login`, `select_account`, `none` et `max_age` de la même manière, mais n'a pas d'interface de consentement : il répond donc à `prompt=consent` par `consent_required`.

### Connexions passant par un fournisseur d'identité {#sign-ins-through-an-identity-provider}

Lorsque authorize envoie l'utilisateur vers une connexion SAML ou OIDC, `prompt=login` et `max_age` accompagnent la requête. Une AuthnRequest SAML porte `ForceAuthn="true"` pour l'un comme pour l'autre. Une requête d'autorisation OIDC amont porte `max_age=N` pour un `max_age`, et `prompt=login` pour un `prompt=login` ou un `max_age=0`. Un `prompt=login` sans `max_age` propre envoie aussi `max_age=0`, qu'OIDC Core tient pour équivalent, afin que le fournisseur doive indiquer `auth_time`. Ils parviennent aux points de terminaison de fédération sur `returnUrl` sous les noms `upstream_reauth` et `upstream_age_limit` ; une interface de connexion personnalisée doit donc transmettre `returnUrl` sans le modifier. Pour une [requête poussée](par), le serveur vérifie en outre lui-même l'exigence poussée.

L'`auth_time` de la session, et donc celui du jeton d'identité, est le moment où le fournisseur dit avoir authentifié l'utilisateur : l'`AuthnInstant` de l'assertion, ou l'`auth_time` de l'id_token amont. Une valeur postérieure à maintenant est lue comme maintenant. Une valeur absente aussi, lorsque la requête ne demande ni `prompt=login` ni `max_age`, ou lorsque la connexion l'accepte ([ci-dessous](#a-provider-that-does-not-say-when-it-authenticated-the-user)). Une fraction ou une chaîne numérique est arrondie à l'entier inférieur ; une valeur qui n'est pas un nombre est refusée avec `login_required` lorsque la requête portait l'un des deux paramètres, et sinon lue comme absente. Terminer un second facteur ici ne le déplace pas.

Si ce moment est trop ancien pour la requête (plus de 5 minutes pour `prompt=login`, plus de `max_age` plus 5 minutes pour `max_age`, les 5 minutes couvrant les écarts d'horloge), aucune session n'est créée, et le client reçoit `error=login_required` à son URI de redirection.

#### Un fournisseur qui ne dit pas quand il a authentifié l'utilisateur {#a-provider-that-does-not-say-when-it-authenticated-the-user}

Un id_token amont sans `auth_time`, ou une assertion sans `AuthnInstant`, ne peut pas répondre à `prompt=login` ou à `max_age` : aucune session n'est créée et le client reçoit `error=login_required`, aussi bien au rappel du fournisseur qu'à la reprise d'une requête poussée (PAR). Une session ouverte par un tel fournisseur ne répond pas non plus à un `max_age` ultérieur : l'utilisateur est de nouveau envoyé se connecter, et le fournisseur doit alors indiquer le moment. Une requête sans aucun des deux paramètres n'est pas concernée.

- [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) n'envoie `auth_time` que s'il est ajouté à l'inscription de l'application en tant que revendication facultative. Ajoutez-le.
- [Google](https://developers.google.com/identity/openid-connect/reference) n'envoie `auth_time` que si la requête d'autorisation le demande dans le paramètre `claims`, qu'Authagonal n'ajoute pas, et ne documente ni `prompt=login` ni `max_age`. Si les clients qui envoient l'un des deux doivent quand même pouvoir se connecter via Google, activez `AllowUnstatedAuthTime` sur cette connexion.

`AllowUnstatedAuthTime` se règle par connexion, OIDC ou SAML, et est désactivé par défaut. Lorsqu'il est activé, l'absence du moment est acceptée et `auth_time` est le moment où la connexion s'est terminée ici. Cela ne montre pas que le fournisseur a de nouveau authentifié l'utilisateur : un client qui envoie `prompt=login` ou `max_age` n'obtient donc pas cette assurance de cette connexion. Un moment que le fournisseur indique est toujours vérifié. Réglez-le à la création de la connexion, ensuite via l'[API d'administration](admin-api), ou dans la configuration d'initialisation, dont la valeur est écrite à chaque démarrage. Une session créée pendant qu'il était activé conserve cette tolérance jusqu'à son terme.

Sans aucun des deux paramètres, rien n'est demandé au fournisseur, et `auth_time` reste le moment que le fournisseur indique : lorsque le fournisseur a réutilisé sa propre session, il peut remonter à des heures ou à des jours. Le serveur n'a pas d'âge maximal par défaut pour un client. Un client qui compare `auth_time` à une limite qui lui est propre devrait envoyer cette limite comme `max_age`.

## Construire une interface de connexion personnalisée {#building-a-custom-login-ui}

La SPA par défaut (`login-app/`) est une implémentation de cette API. Pour construire la vôtre :

1. Servez votre interface aux chemins `/login`, `/forgot-password`, `/reset-password`, `/consent`, `/device`
2. L'endpoint d'autorisation redirige les utilisateurs non authentifiés vers `/login?returnUrl={encoded-authorize-url}`
3. Après une connexion réussie (cookie défini), redirigez l'utilisateur vers `returnUrl`
4. Les liens de réinitialisation du mot de passe utilisent `{Issuer}/login/reset-password?p={token}` (la SPA de connexion est montée sous `/login`), suivi de `&returnUrl=...` ou `&continue_client=...` lorsque la demande est arrivée avec une connexion (voir [Mot de passe oublié](#forgot-password)). Conservez-le sur vos liens pour revenir à la connexion et pour redemander un lien
5. Conservez `returnUrl`, `continue_client` et le `client_id` de la page d'appareil sur vos propres liens, y compris le `returnUrl` avec lequel vous envoyez se connecter une personne déconnectée. Les [jeux de personnalisation](branding#how-a-page-finds-its-client) trouvent le client grâce à eux
6. Au retour, l'erreur d'un fournisseur OIDC aboutit sur `/login?error=oidc_error&error_description=...`, avec le `returnUrl` de la connexion lorsque l'hôte a des [jeux de personnalisation](branding#branding-sets), qu'elle en avait un et que le `state` renvoyé correspond au cookie du navigateur

Votre interface doit être servie depuis la **même origine** que l'API, car :
- l'authentification par cookie utilise `SameSite=Lax` + `HttpOnly`
- l'endpoint d'autorisation redirige vers `/login` (chemin relatif)
- les liens de réinitialisation utilisent `{Issuer}/login/reset-password`

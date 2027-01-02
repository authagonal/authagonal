---
layout: default
title: Authentification multifacteur
locale: fr
---

# Authentification multifacteur (MFA)

Authagonal prend en charge l'authentification multifacteur. Trois méthodes sont disponibles : TOTP (applications d'authentification), WebAuthn/passkeys (clés matérielles et biométrie) et codes de récupération à usage unique. Les passkeys peuvent aussi servir à la [connexion sans mot de passe](#passwordless-passkey-login).

Les connexions fédérées (SAML/OIDC) sont également couvertes : une assertion SAML ou OIDC prouve le premier facteur, pas le second. Un utilisateur fédéré qui a enrôlé une MFA passe par le même défi MFA local qu'une connexion par mot de passe, et une politique `Required` impose l'enrôlement avant l'émission de toute session. La fédération ne suffit à elle seule que lorsque la MFA n'est ni enrôlée ni exigée. Une connexion peut désactiver le défi local avec `ChallengeMfaAfterLogin: false` (voir ci-dessous).

## Méthodes prises en charge {#supported-methods}

| Méthode | Description |
|---|---|
| **TOTP** | Mots de passe à usage unique basés sur le temps (RFC 6238) : 6 chiffres, pas de 30 secondes, SHA-1, vérifiés avec une fenêtre de tolérance d'un pas pour le décalage d'horloge. Fonctionne avec n'importe quelle application d'authentification (Google Authenticator, Authy, 1Password, etc.). Un code déjà accepté ne peut pas être rejoué pendant sa fenêtre de validité. |
| **WebAuthn / Passkeys** | Clés de sécurité matérielles FIDO2, biométrie de la plateforme (Touch ID, Windows Hello) et passkeys synchronisées. Les utilisateurs peuvent enregistrer plusieurs passkeys, et les passkeys permettent de se connecter sans mot de passe. |
| **Codes de récupération** | 10 codes de secours à usage unique (10 caractères tirés d'un alphabet de 32 caractères, affichés sous la forme `XXXXX-XXXXX`) pour récupérer le compte lorsque les autres méthodes ne sont pas disponibles. Stockés hachés et chiffrés au repos. |

## Politique MFA {#mfa-policy}

L'application de la MFA se configure **par client** au moyen de la propriété `MfaPolicy` dans `appsettings.json` :

| Valeur | Comportement |
|---|---|
| `Disabled` (par défaut) | N'impose pas l'enrôlement ; l'interface de configuration en libre-service masque la MFA lorsque tous les clients sont en `Disabled` |
| `Enabled` | Propose l'enrôlement MFA sans l'imposer |
| `Required` | Impose l'enrôlement aux utilisateurs qui n'ont pas de MFA |

Un utilisateur qui a enrôlé une MFA est **toujours soumis au défi lors de la connexion, quelle que soit la politique du client**. La MFA est une propriété de l'utilisateur et de sa session, et non du client qui fait la requête ; une requête passant par un client `Disabled` ne peut donc pas servir à contourner le second facteur d'un utilisateur enrôlé.

```json
{
  "Clients": [
    {
      "ClientId": "my-app",
      "MfaPolicy": "Enabled"
    },
    {
      "ClientId": "admin-portal",
      "MfaPolicy": "Required"
    }
  ]
}
```

La valeur par défaut est `Disabled` : les clients existants ne sont donc pas affectés tant que vous ne l'activez pas.

### Redéfinition par utilisateur {#per-user-override}

Implémentez `IAuthHook.ResolveMfaPolicyAsync` pour redéfinir la politique du client pour certains utilisateurs :

```csharp
public Task<MfaPolicy> ResolveMfaPolicyAsync(
    string userId, string email, MfaPolicy clientPolicy,
    string clientId, CancellationToken ct)
{
    // Force MFA for admin users regardless of client setting
    if (email.EndsWith("@admin.example.com"))
        return Task.FromResult(MfaPolicy.Required);

    // Exempt service accounts
    if (email.EndsWith("@service.internal"))
        return Task.FromResult(MfaPolicy.Disabled);

    return Task.FromResult(clientPolicy);
}
```

La politique résolue régit l'enrôlement (s'il est proposé ou imposé). Elle n'exempte pas du défi un utilisateur déjà enrôlé ; les utilisateurs enrôlés sont toujours soumis au défi.

Voir [Extensibilité](extensibility) pour la documentation complète des hooks.

## Flux de connexion {#login-flow}

Le flux de connexion avec MFA se déroule ainsi :

1. L'utilisateur envoie son e-mail et son mot de passe à `POST /api/auth/login`
2. Le serveur vérifie le mot de passe, puis résout la politique MFA effective
3. Selon la politique et l'état d'enrôlement de l'utilisateur :

| Politique | L'utilisateur a-t-il une MFA ? | Résultat |
|---|---|---|
| Toute | Oui | Renvoie `mfaRequired` : l'utilisateur doit vérifier |
| Toute | Marqué comme ayant la MFA activée, sans aucun identifiant enregistré | Renvoie `mfaSetupRequired` : l'utilisateur doit s'enrôler |
| `Disabled` / `Enabled` | Non | Cookie défini, connexion terminée |
| `Required` | Non | Renvoie `mfaSetupRequired` : l'utilisateur doit s'enrôler |

Un compte peut être marqué comme ayant la MFA activée et n'avoir aucun identifiant du tout ; c'est le plus souvent un compte [migré depuis ASP.NET Identity](migration#two-factor-users) avec des codes par e-mail ou SMS. Il n'y a rien avec quoi le mettre au défi ; la connexion lui demande donc de s'enrôler, que ce soit par mot de passe ou via une connexion SAML ou OIDC qui impose un défi MFA. Cela ne s'applique que lorsqu'aucun identifiant confirmé n'existe (un enrôlement à moitié terminé ne compte pas). Un compte qui a un identifiant enregistré, quel qu'il soit, est mis au défi, même lorsque cet identifiant ne peut pas être utilisé pour l'instant (codes de récupération épuisés, passkey que cet hôte ne peut pas vérifier, secret qui ne se déchiffre plus) ; un administrateur doit alors réinitialiser sa MFA.

### Défi MFA {#mfa-challenge}

Lorsque `mfaRequired` est renvoyé, la réponse de connexion inclut un `challengeId`, les `methods` dont dispose l'utilisateur et (lorsque l'utilisateur a des passkeys) les options d'assertion `webAuthn`. Le client redirige vers une page de défi MFA où l'utilisateur effectue la vérification avec l'une de ses méthodes enrôlées via `POST /api/auth/mfa/verify` :

```json
{
  "challengeId": "...",
  "method": "totp",
  "code": "123456"
}
```

`method` vaut `totp`, `recovery` ou `webauthn` (WebAuthn envoie une `assertion` au lieu d'un `code`).

Les défis expirent au bout de 5 minutes (configurable via `Auth:MfaChallengeExpiryMinutes`) et sont consommés lorsque la vérification réussit.

#### Nombre de tentatives {#retry-budget}

Un code erroné ne fait pas perdre le défi. Le point de terminaison de vérification valide d'abord le code et ne consomme le défi qu'en cas de réussite ; un chiffre TOTP mal saisi peut donc simplement être ressaisi avec le même `challengeId`. Les tentatives échouées renvoient `invalid_code` (ou `assertion_failed` pour WebAuthn) avec un 401 et incrémentent un compteur borné sur le défi ; la cinquième tentative erronée consomme le défi et renvoie `too_many_attempts`, ce qui oblige à se reconnecter. Cela vaut pour les trois méthodes.

Le budget par défi est un raccourci, pas la limite de sécurité ; deux barrières supplémentaires s'appliquent donc à `POST /api/auth/mfa/verify` :

- **Limitation de débit par utilisateur.** Au-delà de 10 tentatives de vérification par minute pour un même utilisateur, la réponse est `too_many_attempts` avec un 429, quel que soit le `challengeId` utilisé.
- **Verrouillage de compte partagé.** Chaque code erroné est aussi décompté du même compteur de tentatives échouées que l'étape du mot de passe (`Auth:MaxFailedAttempts`, `Auth:LockoutDurationMinutes`). Lorsque ce compteur se déclenche, le défi est consommé et la réponse est `locked_out` (423). Tant que le compte est verrouillé, la vérification est refusée avec `locked_out` avant même que le code soit contrôlé.

Seuls des identifiants confirmés peuvent satisfaire une vérification ; un enrôlement commencé mais jamais terminé ne compte pas comme facteur.

Un défi absent, expiré ou déjà consommé renvoie `invalid_challenge`.

### Connexions fédérées {#federated-logins}

Après une assertion SAML ou OIDC réussie, le serveur résout la même politique MFA effective. Un utilisateur enrôlé en MFA est redirigé vers la page de défi MFA hébergée (avec un `challengeId`) au lieu de recevoir une session ; un utilisateur sans MFA soumis à une politique `Required`, ou un utilisateur marqué comme ayant la MFA activée sans aucun identifiant enregistré, est redirigé vers la page de configuration MFA, avec le jeton de configuration dans un cookie HttpOnly plutôt que dans l'URL. La session n'est marquée comme authentifiée par MFA qu'une fois la vérification terminée.

Ce défi est propre à chaque connexion : une connexion SAML ou OIDC dont `ChallengeMfaAfterLogin` vaut `false` ignore le défi local pour les utilisateurs qui arrivent par elle. La valeur par défaut est `true`.

### Enrôlement imposé {#forced-enrollment}

Lorsque `mfaSetupRequired` est renvoyé, la réponse inclut un `setupToken`. Ce jeton authentifie l'utilisateur auprès des points de terminaison de configuration MFA (via l'en-tête `X-MFA-Setup-Token`), afin qu'il puisse enrôler une méthode avant d'obtenir une session par cookie. Les jetons de configuration expirent au bout de 15 minutes (configurable via `Auth:MfaSetupTokenExpiryMinutes`).

## Enrôlement MFA {#enrolling-mfa}

Les utilisateurs enrôlent une MFA via les points de terminaison de configuration en libre-service. Ceux-ci exigent soit une session par cookie authentifiée, soit un jeton de configuration. Un jeton de configuration ne modifie plus les méthodes de connexion dès que le compte a un facteur (MFA activée et un authentificateur ou une passkey confirmés, ou un code de récupération non utilisé) : les appels de configuration et de confirmation répondent alors `403 mfa_required`, et l'utilisateur se reconnecte avec ce facteur.

### Quelles sessions peuvent modifier les facteurs {#which-sessions-can-change-factors}

L'enrôlement du **premier** facteur fonctionne depuis une session ouverte avec le seul mot de passe ou avec un jeton de configuration. Dès qu'un compte a un facteur actif (la MFA est activée et un identifiant TOTP ou passkey confirmé, ou un code de récupération inutilisé, est enregistré), ajouter, supprimer et régénérer des facteurs exige une session ayant effectué une authentification multifacteur : un défi vérifié, une connexion par passkey ou une connexion par un IdP externe. Toute autre session reçoit `403 mfa_required` ; reconnectez-vous avec le second facteur et réessayez.

Le tampon de sécurité du compte est renouvelé avant que le premier facteur ne devienne actif. La session qui a effectué l'enrôlement est réémise avec le nouveau tampon et marquée comme authentifiée par MFA : elle reste donc connectée. Les autres sessions par cookie prennent fin lors de leur prochaine vérification du tampon (`Auth:SecurityStampRevalidationMinutes`), et ces points de terminaison, `/connect/authorize`, l'approbation d'un appareil et le consentement les refusent immédiatement. Les jetons de rafraîchissement OAuth ne sont pas liés au tampon et continuent de fonctionner. Si quelqu'un d'autre met fin aux sessions du compte pendant l'activation du facteur (un administrateur définit un mot de passe ou réinitialise les seconds facteurs), la session qui s'inscrivait n'est pas conservée, la confirmation n'aboutit pas et le facteur n'est pas conservé : l'utilisateur se reconnecte.

Un premier facteur, authentificateur ou passkey, n'est pas conservé si l'écriture qui active l'authentification multifacteur est refusée trois fois de suite parce que d'autres modifications du compte arrivent à chaque fois : le facteur est de nouveau retiré et la confirmation répond `409` `concurrent_update`. Recommencez la configuration depuis la même session, ou avec le même jeton de configuration, qui expire au moment où il aurait expiré. Si quelqu'un d'autre a entre-temps mis fin aux sessions du compte, reconnectez-vous.

Les jetons de configuration et les défis MFA sont liés au tampon sous lequel ils ont été émis. S'il change (un changement de mot de passe, par exemple), ils sont refusés et l'utilisateur se reconnecte. Un lien de vérification d'e-mail envoyé avant l'enrôlement cesse aussi de fonctionner. Un utilisateur qui a un mot de passe confirme l'adresse par une réinitialisation du mot de passe ; pour un compte qui n'en a pas, un administrateur envoie un nouvel e-mail de vérification (`POST /api/v1/profile/{userId}/send-verification-email`, voir l'[API d'administration](admin-api#send-verification-email)).

### Configuration TOTP {#totp-setup}

1. Appelez `POST /api/auth/mfa/totp/setup`, qui renvoie un code QR (`data:image/png;base64,...`), une `manualKey` (en Base32, pour la saisie manuelle) et un jeton de configuration
2. L'utilisateur scanne le code QR avec son application d'authentification
3. L'utilisateur saisit le code à 6 chiffres pour confirmer : `POST /api/auth/mfa/totp/confirm`

L'étape de confirmation est limitée comme la vérification : au-delà de 10 tentatives par minute pour un même utilisateur depuis des sessions connectées, ou de 10 avec des jetons de configuration, la réponse est `too_many_attempts` (429), et avec un jeton de configuration, le cinquième code erroné consomme le défi de configuration. Un enrôlement non confirmé expire au bout de 30 minutes (`setup_expired`). Appeler de nouveau setup laisse en place une configuration antérieure inachevée jusqu'à son expiration ; n'importe laquelle des configurations commencées en parallèle peut donc être celle que l'on confirme. Exception : un compte marqué pour la MFA sans aucun facteur confirmé ; là, une autre configuration avec un jeton de configuration supprime la précédente, et confirmer la précédente répond `400 invalid_setup_token`. Tant que des nœuds en v0.32.0 tournent à côté de nœuds mis à niveau, une confirmation sur un ancien nœud ne supprime pas les autres configurations inachevées ; si l'authentificateur est ensuite retiré sur un ancien nœud, ce nœud peut demander au compte un second facteur qu'il n'a pas. Un nœud mis à niveau propose une nouvelle configuration, et une réinitialisation MFA par un administrateur règle la situation. Setup est limité à 10 appels en 30 minutes pour un utilisateur depuis des sessions connectées, et à 10 de plus avec des jetons de configuration ; au-delà, il répond `too_many_attempts` (429). Un appel refusé ne supprime rien : le dernier code QR peut toujours être confirmé. Une fois une application d'authentification confirmée, les autres configurations d'authentificateur inachevées du compte sont supprimées ; confirmer une passkey les supprime aussi. Un compte n'a qu'une application d'authentification : une fois l'une confirmée, en confirmer une autre répond `409` `totp_already_enrolled`, comme setup. De deux confirmées au même instant, une au plus est conservée ; si aucune ne l'est, recommencez la configuration.

### Configuration WebAuthn / passkey {#webauthn--passkey-setup}

1. Appelez `POST /api/auth/mfa/webauthn/setup`, qui renvoie un `setupToken` et des `PublicKeyCredentialCreationOptions`
2. Le client appelle `navigator.credentials.create()` avec ces options
3. Envoyez la réponse d'attestation à `POST /api/auth/mfa/webauthn/confirm`

L'enrôlement d'une passkey exige au préalable un identifiant TOTP confirmé (`totp_required_first`). Les passkeys sont une commodité propre à chaque appareil, ajoutée par-dessus un facteur de base portable ; chaque compte conserve ainsi un facteur indépendant de l'appareil, et une politique `Required` ne peut pas être satisfaite par une passkey seule.

Les utilisateurs peuvent enregistrer plusieurs passkeys (une par appareil). Un identifiant d'authentificateur déjà enregistré (sur n'importe quel compte, y compris celui de l'utilisateur qui s'enrôle) est refusé avec `credential_already_registered` (409). Réenrôler un authentificateur déjà enrôlé créerait une seconde ligne d'identifiant partageant le même identifiant d'authentificateur : son compteur de signatures repartirait de zéro, ce qui affaiblirait la détection de clonage, et la suppression de l'une ou l'autre ligne retirerait l'entrée de recherche dont dépendent les deux. L'entrée de recherche est réservée par une écriture d'insertion conditionnée à l'absence, de sorte que deux enregistrements du même identifiant d'authentificateur ne peuvent pas réussir tous les deux. Les utilisateurs dont le domaine de messagerie est acheminé vers un IdP externe via le SSO imposé ne peuvent pas enrôler de passkey locale (`sso_managed`), car celle-ci contournerait l'IdP et son déprovisionnement.

### Hôte de la partie de confiance {#relying-party-host}

L'identifiant et l'origine de la partie de confiance FIDO2 sont résolus pour chaque requête à partir de l'hôte ; chaque nom d'hôte de locataire est donc sa propre partie de confiance. Définissez `Auth:WebAuthnAllowedHosts` avec les noms d'hôte que vous servez, afin qu'un hôte absent de cette liste ne puisse pas agir comme partie de confiance. Une liste vide (la valeur par défaut) conserve le comportement précédent plutôt que de bloquer les utilisateurs de passkeys existants lors d'une mise à niveau, et elle est journalisée comme une lacune à la première utilisation. Ce n'est pas un état sûr à long terme. Définir aussi `AllowedHosts` dans `appsettings.json`, afin que le filtrage d'hôtes d'ASP.NET Core rejette les en-têtes `Host` non reconnus avant l'exécution de tout gestionnaire, constitue la couche extérieure la moins coûteuse.

Indépendamment de cette liste, chaque identifiant enregistre la partie de confiance sous laquelle il a été enrôlé et est refusé partout ailleurs. C'est la partie sur laquelle la requête n'a aucune prise : sinon, les deux cérémonies construisent leurs attentes à partir du même en-tête `Host` que celui qu'elles vérifient ; l'origine et le `rpIdHash` seraient alors comparés à une valeur fournie par l'appelant, et un hôte intermédiaire qui transmet son propre `Host` verrait la liaison à l'origine, la propriété qui rend une passkey résistante à l'hameçonnage, le valider au lieu de l'en empêcher. Les identifiants enrôlés avant l'enregistrement du RP ID n'en portent aucun et continuent de fonctionner ; ils acquièrent la liaison lorsqu'ils sont réenrôlés.

### Codes de récupération {#recovery-codes}

Appelez `POST /api/auth/mfa/recovery/generate` pour générer 10 codes à usage unique. Au moins une méthode principale confirmée (TOTP ou WebAuthn) doit être enrôlée au préalable (`primary_method_required`), et l'appel exige une véritable session authentifiée : un jeton de configuration reçoit `session_required` (403).

Chaque code comporte 10 caractères tirés d'un alphabet de 32 caractères, affichés en deux groupes de cinq (`XXXXX-XXXXX`).

Régénérer les codes remplace tous les codes de récupération existants. Chaque code n'est utilisable qu'une seule fois ; un code utilisé est marqué comme consommé et n'est plus accepté.

Les codes ne sont jamais stockés en clair : chaque code est haché, et le hachage est en outre chiffré au repos avec le fournisseur de secrets du locataire ; un vidage du stockage ne livre donc que du texte chiffré, et non un hachage exposé à une attaque par force brute hors ligne.

## Connexion sans mot de passe par passkey {#passwordless-passkey-login}

Les passkeys ne sont pas qu'un second facteur : un utilisateur qui a enrôlé une passkey peut se connecter sans mot de passe.

1. `POST /api/auth/mfa/passwordless/begin` renvoie un `challengeId` et des `options` d'assertion pour les identifiants détectables, de sorte que l'authentificateur propose toute passkey résidente pour le site
2. Le client appelle `navigator.credentials.get()` avec ces options
3. `POST /api/auth/mfa/passwordless/complete` avec `{ challengeId, assertion }` : le serveur identifie l'utilisateur à partir de la passkey elle-même et le connecte

La page de connexion hébergée intègre ce mécanisme au champ e-mail via la médiation conditionnelle (saisie automatique des passkeys) : lorsque le navigateur la prend en charge, une passkey disponible est proposée comme suggestion de saisie automatique, sans interface supplémentaire.

Une passkey est une authentification forte résistante à l'hameçonnage ; la session obtenue porte donc le marqueur MFA et n'est pas soumise à un nouveau défi. Si le domaine de messagerie de l'utilisateur est acheminé vers un IdP externe via le SSO imposé, la connexion sans mot de passe est refusée par une réponse 409 `sso_required` qui inclut l'URL de redirection SSO, afin qu'une passkey locale ne puisse pas contourner l'IdP.

Tant qu'un [changement d'adresse](scim#a-change-of-address) fait par un annuaire n'est pas prouvé, une connexion par passkey reçoit la réponse `403 address_changed`, ou `403 address_changed_contact_admin` lorsqu'une [règle de connexion](organizations#sign-in-rules) exclut le mot de passe.

## Gestion de la MFA {#managing-mfa}

### Libre-service utilisateur {#user-self-service}

- `GET /api/auth/mfa/status` : affiche les méthodes enrôlées (indique aussi si la MFA est proposée par au moins un client)
- `DELETE /api/auth/mfa/credentials/{id}` : supprime un identifiant précis

La suppression d'un identifiant exige une véritable session authentifiée ; un jeton de configuration n'autorise que l'ajout d'un premier facteur et reçoit ici `session_required`, de sorte qu'un jeton de configuration divulgué ne peut pas affaiblir la MFA d'un utilisateur.

Si la dernière méthode principale est supprimée, la MFA est désactivée pour l'utilisateur.

### API d'administration {#admin-api}

Les administrateurs peuvent gérer la MFA de n'importe quel utilisateur via l'[API d'administration](admin-api) :

- `GET /api/v1/profile/{userId}/mfa` : affiche l'état MFA d'un utilisateur
- `DELETE /api/v1/profile/{userId}/mfa` : réinitialise toute la MFA (pour les utilisateurs bloqués)
- `DELETE /api/v1/profile/{userId}/mfa/{id}` : supprime un identifiant précis

### Hooks d'audit {#audit-hooks}

Implémentez `IAuthHook.OnMfaVerifiedAsync` pour journaliser les événements MFA :

```csharp
public Task OnMfaVerifiedAsync(
    string userId, string email, string mfaMethod, CancellationToken ct)
{
    logger.LogInformation("MFA verified for {Email} via {Method}", email, mfaMethod);
    return Task.CompletedTask;
}
```

Tout le cycle de vie de la MFA dispose de hooks : `OnMfaVerifyFailedAsync` (une tentative de vérification échouée), `OnMfaEnrolledAsync` (une méthode confirmée), `OnMfaCredentialRemovedAsync` (un identifiant supprimé, avec un indicateur précisant si cela a désactivé la MFA) et `OnRecoveryCodesRegeneratedAsync`.

## Interface de connexion personnalisée {#custom-login-ui}

Si vous créez une interface de connexion personnalisée, gérez ces réponses de `POST /api/auth/login` :

1. **Connexion normale** : `{ userId, email, name }` avec cookie défini. Redirigez vers `returnUrl`.
2. **MFA exigée** : `{ mfaRequired: true, challengeId, methods, webAuthn? }`. Affichez le formulaire de défi MFA.
3. **Configuration MFA exigée** : `{ mfaSetupRequired: true, setupToken }`. Affichez le parcours d'enrôlement MFA.

Pour les erreurs de `POST /api/auth/mfa/verify` : `invalid_code` et `assertion_failed` permettent de réessayer avec le même `challengeId` (dans la limite du nombre de tentatives) ; `too_many_attempts` et `invalid_challenge` sont définitives : renvoyez alors l'utilisateur vers le formulaire de connexion.

Voir [API d'authentification](auth-api) pour la référence complète des points de terminaison.

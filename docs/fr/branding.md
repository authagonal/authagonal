---
layout: default
title: Personnalisation de l'apparence
locale: fr
---

# Personnaliser l'apparence de l'interface de connexion

La SPA de connexion se configure à l'exécution au moyen d'un fichier `branding.json` servi depuis la racine web. Aucune recompilation n'est nécessaire : il suffit de monter votre configuration et vos ressources.

## Fonctionnement {#how-it-works}

Au démarrage, la SPA récupère `/branding.json`. Si le fichier n'existe pas ou est inaccessible, les valeurs par défaut sont utilisées. (Un serveur hôte peut aussi intégrer la configuration directement dans la page, sous forme d'une charge utile d'amorçage `<script type="application/json" id="authagonal-boot">` ; lorsqu'elle est présente, la SPA la lit au lieu d'effectuer la requête.) La configuration contrôle :

- le nom de l'application (affiché dans l'en-tête et le titre de la page) ;
- l'image du logo, avec une « pastille » d'arrière-plan facultative propre à chaque mode ;
- la couleur principale (boutons, liens, anneaux de focus), avec une variante facultative pour le mode sombre ;
- les couleurs d'arrière-plan de la page et de la carte, pour chaque mode ;
- la visibilité des liens de mot de passe oublié et d'inscription ;
- le mode sombre par défaut (clair / selon le système d'exploitation / sombre) ;
- les options du sélecteur de langue ;
- le pied de page « Propulsé par Authagonal » ;
- du CSS personnalisé pour un style plus poussé.

Un hôte qui a plusieurs applications peut donner à un client OAuth sa propre apparence avec un [jeu de personnalisation](#branding-sets).

## Nom de l'organisation {#organisation-name}

Sur un hôte multi-locataire qui résout une organisation pour la requête (par exemple un domaine personnalisé rattaché à un seul client), la charge utile `authagonal-boot` peut porter un troisième membre, à côté de `branding` et de `providers` :

```json
{
  "branding": { "appName": "Acme Corp", "...": "..." },
  "providers": {
    "providers": [
      { "connectionId": "acme-idp", "name": "Acme IdP", "loginUrl": "/oidc/acme-idp/login", "type": "oidc", "iconUrl": null }
    ],
    "autoChallenge": null,
    "turnstileSiteKey": null
  },
  "organization": { "id": "org_123", "slug": "widgets-inc", "name": "Widgets Inc" }
}
```

`organization` vaut `null` (ou le membre est absent) lorsque la requête n'a été résolue vers aucune organisation : un déploiement mono-locataire, ou un déploiement sans domaine personnalisé rattaché pour cet hôte. La bibliothèque résout elle-même l'organisation d'une requête anonyme, antérieure à l'authentification, dans l'ordre décrit dans [Organisations](organizations#organizations-on-the-login-page) : d'abord un rattachement d'hôte faisant autorité, puis l'organisation de la demande d'autorisation, puis une restriction de client à une seule entrée. Un hôte qui dispose de sa propre résolution avant authentification (Authagonal Cloud en rattache une par domaine personnalisé) définit ce rattachement via `ITenantContext` (`OrganizationId` avec `OrganizationIdIsAuthoritative`), que `LoginBootPayloadBuilder.BuildAsync` résout par `PreAuthOrganizationResolver`, ou construit lui-même un enregistrement `LoginBootPayload` et le transmet à `LoginBootPayloadBuilder.InjectIntoShell`. `BuildAsync` ne prend aucun argument d'organisation.

Lorsque `organization.name` est présent et diffère de `branding.appName`, lu après la fusion de l'éventuel [jeu de personnalisation](#branding-sets) et de la personnalisation de l'organisation (comparaison insensible à la casse, après suppression des espaces en début et en fin, afin qu'une organisation portant le même nom que le locataire ne produise pas « Acme / Connexion à Acme »), la carte de connexion affiche un sous-titre sous le titre : « Connexion à {name} » (`data-testid="login-org-name"`, clé i18n `login.signingInTo`). Il est affiché une seule fois, par l'en-tête partagé `AuthLayout`, de sorte que chaque route montée par son intermédiaire (connexion, inscription, mot de passe oublié et réinitialisation, pages de défi et de configuration MFA, page d'appareil, consentement et consentement d'agent, octrois et compte) l'affiche de manière identique. Rien n'est affiché, et l'en-tête conserve son espacement normal, lorsque `organization` est absent, vaut `null` ou que son nom correspond à `branding.appName`.

## Personnalisation par organisation {#organisation-branding}

Lorsque la requête se résout en une organisation, son `BrandingJson` est fusionné champ par champ avec la personnalisation située en dessous : celle du locataire, surmontée du [jeu de personnalisation](#branding-sets) du client lorsque la page en a un. Le résultat est le membre `branding` de la charge utile d'amorçage. Un champ nul ou absent hérite de la valeur en dessous, les clés inconnues sont ignorées, une valeur d'un type incorrect conserve la valeur en dessous pour cette clé, `languages` remplace la liste en dessous, et un document mal formé ne change rien. Une organisation ne peut pas définir `showRegistration`. Les règles figurent dans [Organisations](organizations#organization-branding) (`OrganizationBranding.Merge`).

Le serveur autonome construit la charge utile d'amorçage avec `LoginBootPayloadBuilder` pour les routes de connexion (`/login`, `/accept-invite` et les autres routes de la SPA ; la racine `/` est servie sous la forme de l'`index.html` simple, sans charge utile, et n'affiche donc aucune organisation), et `MapAuthagonalLoginFallback()` l'intègre sous la forme `<script type="application/json" id="authagonal-boot">` juste avant `</head>`. `branding.json` est relu à chaque requête : une modification du fichier monté s'applique donc immédiatement ; un fichier absent ou mal formé est traité comme `{}` (avec un avertissement s'il est mal formé). En cas d'échec, l'`index.html` simple est servi et la SPA récupère `/branding.json` comme avant.

## Personnalisation de la marque de l'organisation dans les e-mails d'invitation {#organisation-branding-in-invitation-emails}

`Organization.BrandingJson` est un objet JSON qui appartient à l'hôte. Outre la page de connexion ([ci-dessus](#organisation-branding)), la bibliothèque le lit dans l'e-mail d'invitation (`IEmailService.SendUserInviteEmailAsync`, voir [Organisations](organizations#inviting-people)). Pour une invitation dans une organisation, l'expéditeur intégré en tire `appName`, `logoUrl` et `primaryColor`, champ par champ, par-dessus les valeurs par défaut de l'e-mail lui-même : `Authagonal`, aucun logo et `#2563eb` (les valeurs par défaut de l'application de connexion). Un champ absent, vide ou qui n'est pas une chaîne est considéré comme non défini ; un logo doit être une URL `https` absolue et une couleur une couleur CSS simple (hexadécimal, `rgb()`/`hsl()` ou mot-clé), faute de quoi il est également considéré comme non défini. Un JSON mal formé est ignoré : une invitation n'est jamais refusée à cause de la personnalisation de la marque d'une organisation.

L'objet est le titre localisé de l'invitation et le nom de l'application, le corps nomme l'organisation, et chaque valeur est encodée en HTML. Une invitation simple (sans organisation) utilise les valeurs par défaut et nomme l'expéditeur (`Email:SenderName`, sinon `Authagonal`).

Un hôte doté de son propre `IEmailService` n'est pas concerné. Le `SendUserInviteEmailAsync` par défaut de l'interface envoie l'e-mail de réinitialisation de mot de passe avec le lien d'acceptation ; redéfinissez-le pour envoyer une invitation à votre propre marque. La page qu'ouvre le lien, `/accept-invite`, fait partie de l'application de connexion et reprend le `branding.json` du locataire, avec par-dessus celui de l'organisation que nomme son paramètre `organization` ([ci-dessus](#organisation-branding)). Le lien intégré ne nomme aucun client : la page n'a donc pas de [jeu de personnalisation](#branding-sets).

## Jeux de personnalisation {#branding-sets}

Un jeu de personnalisation est un ensemble nommé de réglages de marque pour les pages de connexion. Un hôte définit les jeux dont il a besoin, et chaque client OAuth en nomme au plus un. Plusieurs clients peuvent partager un jeu. Une personne qui se connecte à un client qui nomme un jeu voit les pages de connexion avec ce jeu.

Aucune page ne change d'apparence tant qu'aucun jeu n'existe et qu'aucun client n'en nomme un. Un jeu ne modifie aucun e-mail.

### Définir un jeu et le nommer {#define-a-set-and-name-it}

Un jeu a un nom et un document de personnalisation de la même forme que `branding.json`. Définissez les jeux dans la [configuration](configuration#branding-sets) ou via l'[API d'administration](admin-api#branding-sets). Un client nomme son jeu dans `BrandingSet` (configuration) ou `brandingSet` (API d'administration) :

```json
{
  "BrandingSets": [
    { "Name": "reader", "Branding": { "appName": "Reader", "primaryColor": "#0f766e" } },
    { "Name": "planner", "Branding": { "appName": "Planner", "primaryColor": "#7c3aed" } }
  ],
  "Clients": [
    { "ClientId": "reader-web", "BrandingSet": "reader" },
    { "ClientId": "planner-web", "BrandingSet": "planner" }
  ]
}
```

Un nom compte de 1 à 64 lettres ASCII, chiffres, `-`, `_` et `.`, et commence par une lettre ou un chiffre. Les noms sont sensibles à la casse : `reader` et `Reader` sont deux jeux. L'enregistrement dynamique de clients ne peut pas donner un jeu à un client.

### Les trois couches {#the-three-layers}

La personnalisation d'une page se construit champ par champ, dans cet ordre :

1. la personnalisation du locataire (`branding.json`) ;
2. puis le jeu du client ;
3. puis celle de l'[organisation](#organisation-branding).

Une couche plus tardive l'emporte pour chaque champ qu'elle définit. Un champ nul ou absent hérite. `languages` remplace la liste entière.

Par exemple :

| Champ | Locataire | Jeu `reader` | Organisation | La page affiche |
|---|---|---|---|---|
| `appName` | `Acme Corp` | `Reader` | | `Reader` |
| `primaryColor` | `#1a56db` | `#0f766e` | | `#0f766e` |
| `logoUrl` | `/branding/acme.svg` | `/branding/reader.svg` | `/branding/widgets.svg` | `/branding/widgets.svg` |
| `supportEmail` | `help@acme.com` | | | `help@acme.com` |

La ligne « Connexion à {organisation} » suit sa [règle habituelle](#organisation-name), évaluée par rapport à l'`appName` fusionné, ici `Reader`.

### Ce qu'un jeu peut définir {#what-a-set-may-set}

Un jeu peut définir tous les champs que `branding.json` peut définir, les 19 des [Options](#options) :

`appName`, `logoUrl`, `primaryColor`, `supportEmail`, `showForgotPassword`, `showRegistration`, `customCssUrl`, `welcomeTitle`, `welcomeSubtitle`, `languages`, `poweredBy`, `darkMode`, `lightBg`, `lightCardBg`, `darkBg`, `darkCardBg`, `darkPrimaryColor`, `lightLogoBg`, `darkLogoBg`.

Cela inclut `showRegistration`, qu'une organisation ne peut toujours pas définir. Toute autre clé est conservée avec le jeu et n'a aucun effet. Les couleurs d'e-mail en font partie.

### Comment une page trouve son client {#how-a-page-finds-its-client}

Une page de connexion lit son client dans sa propre adresse. Elle utilise le premier de ces éléments qui est présent :

1. le `client_id` de son `returnUrl` ;
2. son propre paramètre `client_id` (la connexion d'un appareil) ;
3. son paramètre `continue_client` (un lien d'un e-mail).

Le premier présent décide. Si ce client est inconnu, désactivé ou ne nomme aucun jeu, la page n'a pas de jeu, et le suivant n'est pas essayé. L'organisation est trouvée comme sans jeux.

Un jeu n'est pas privé : toute personne qui connaît un identifiant de client peut ouvrir une page de connexion qui porte son jeu.

Le jeu parvient à la page dans la charge utile `authagonal-boot`. Le serveur autonome l'envoie sur toutes les routes de connexion sauf la racine `/`. Un hôte qui sert lui-même l'application de connexion a besoin de cette charge utile, fournie par `LoginBootPayloadBuilder`, pour afficher des jeux.

### Quelles pages conservent le client {#which-pages-keep-the-client}

Le client de la connexion la suit sur :

- les pages de connexion, d'inscription et de mot de passe oublié, et les liens entre elles ;
- les pages de défi et de configuration MFA, et la page de consentement ;
- le lien de réinitialisation du mot de passe envoyé par e-mail. La page de réinitialisation conserve la connexion sur ses liens pour se connecter et pour redemander un lien ;
- les adresses `/login` auxquelles mène un lien de confirmation d'e-mail, y compris celles en échec, et le lien de connexion sur sa propre petite page ;
- le retour d'une connexion externe qui a un `returnUrl`, y compris l'erreur d'un fournisseur OIDC, comme une connexion annulée ;
- le `verification_uri_complete` d'un appareil. Il porte `client_id` lorsque le client nomme un jeu, et la page d'appareil le conserve pendant la connexion.

Celles-ci ne reçoivent pas la personnalisation du client :

- un code d'appareil saisi sur `verification_uri`. Cette personne n'a nommé aucun client, et rechercher le code avant la connexion permettrait à quiconque de tester des codes ;
- une réinitialisation de mot de passe demandée, ou un compte créé, sur une page qui n'a que `continue_client`. Le lien envoyé par e-mail (pour réinitialiser le mot de passe ou confirmer l'adresse) reporte un `returnUrl`, et cette page n'en a pas ;
- la page de consentement d'agent, sauf si son `returnUrl` nomme un client. L'identifiant dans son chemin est l'agent, pas l'application ;
- `/account` et `/grants` ouvertes seules ;
- la petite page serveur qu'ouvre un lien de confirmation d'e-mail, qui n'a pas de personnalisation ;
- un hôte qui sert l'application de connexion sans la charge utile d'amorçage.

### Quand un jeu ne peut pas être obtenu {#when-a-set-cannot-be-had}

Un jeu n'empêche jamais une page. La page est servie avec la personnalisation du locataire, ou celle de l'organisation, lorsque :

- le client est inconnu ou désactivé, ou ne nomme aucun jeu ;
- le client nomme un jeu qui n'existe pas. Le journal contient un avertissement qui nomme le jeu ;
- un magasin échoue, ou n'a pas répondu en deux secondes. Le journal contient un avertissement.

Une valeur d'un type incorrect dans un jeu conserve la valeur en dessous pour ce champ, avec un avertissement qui nomme le jeu.

Le magasin de jeux, `IBrandingSetStore` (`Authagonal.Core.Stores`), est facultatif. Les fournisseurs Azure, AWS et SQL en enregistrent un, et leurs magasins de clients conservent le nom du jeu. Un hôte doté de son propre fournisseur qui veut des jeux enregistre cette interface et conserve `OAuthClient.BrandingSet` dans son magasin de clients. Un hôte dont le fournisseur n'en enregistre aucun démarre et sert comme avant : les pages n'ont pas de jeu, les routes d'administration répondent `501`, et la section `BrandingSets` est ignorée avec un avertissement.

### Revenir en arrière {#undo-it}

- **Un client.** Envoyez `"brandingSet": ""` ou `null` dans un `PUT` sur le [client](admin-api#clients). Dans la configuration, définissez `"BrandingSet": ""` ; retirer la clé conserve la valeur enregistrée. Une entrée `Clients` de la configuration qui nomme un jeu le remet au démarrage suivant : modifiez-la donc aussi.
- **Un jeu.** `DELETE /api/v1/branding-sets/{name}`. Les clients qui le nomment conservent le nom et reviennent à la personnalisation du locataire. Un nouveau jeu portant ce nom s'applique de nouveau à eux. Retirez-le aussi de la section `BrandingSets`, sinon il revient au démarrage suivant.

Une modification faite via l'API d'administration apparaît sur la page suivante servie, sans redémarrage.

## Configuration {#configuration}

Placez un fichier `branding.json` dans le répertoire `wwwroot/` (ou montez-le dans le conteneur Docker) :

```json
{
  "appName": "Acme Corp",
  "logoUrl": "/branding/logo.svg",
  "primaryColor": "#1a56db",
  "darkPrimaryColor": "#3b82f6",
  "darkMode": "auto",
  "supportEmail": "help@acme.com",
  "showForgotPassword": true,
  "customCssUrl": "/branding/custom.css"
}
```

### Options {#options}

| Propriété | Type | Valeur par défaut | Description |
|---|---|---|---|
| `appName` | `string` | `"Authagonal"` | Affiché dans l'en-tête et le titre de l'onglet du navigateur |
| `logoUrl` | `string \| null` | `null` | URL d'une image de logo. Lorsqu'elle est définie, elle remplace l'en-tête textuel. |
| `primaryColor` | `string` | `"#2563eb"` | Couleur hexadécimale des boutons, des liens et des indicateurs de focus |
| `supportEmail` | `string \| null` | `null` | Adresse e-mail de contact du support (réservée à un usage futur) |
| `showForgotPassword` | `boolean` | `true` | Affiche ou masque le lien « Mot de passe oublié ? » sur la page de connexion |
| `showRegistration` | `boolean` | `false` | Affiche ou masque le lien d'inscription en libre-service |
| `customCssUrl` | `string \| null` | `null` | URL d'un fichier CSS personnalisé chargé après les styles par défaut |
| `welcomeTitle` | `LocalizedString` | `null` | Message d'accueil facultatif affiché sous l'en-tête sur les pages d'authentification (chaîne simple ou `{ "en": "...", "de": "..." }`). Rien n'est affiché lorsqu'il n'est pas défini. |
| `welcomeSubtitle` | `LocalizedString` | `null` | Ligne facultative sous `welcomeTitle`, sous la même forme. Rien n'est affiché lorsqu'elle n'est pas définie. |
| `languages` | `array \| null` | `null` | Options du sélecteur de langue (`[{ "code": "en", "label": "English" }, ...]`). `null` affiche toutes les langues livrées, à l'exception des locales fantaisie (voir [Localisation](localization)). |
| `poweredBy` | `boolean` | `true` | Affiche ou masque le pied de page « Propulsé par Authagonal » sur les pages d'authentification |
| `darkMode` | `"off" \| "auto" \| "force"` | `"auto"` | Thème par défaut lorsque le visiteur n'en a pas choisi : `"off"` (clair uniquement), `"auto"` (suit la préférence du système d'exploitation), `"force"` (toujours sombre). Le sélecteur de thème du visiteur reste prioritaire. |
| `lightBg` | `string \| null` | `null` | Couleur d'arrière-plan de la page en mode clair |
| `lightCardBg` | `string \| null` | `null` | Couleur d'arrière-plan de la carte ou du formulaire en mode clair |
| `darkBg` | `string \| null` | `null` | Couleur d'arrière-plan de la page en mode sombre |
| `darkCardBg` | `string \| null` | `null` | Couleur d'arrière-plan de la carte ou du formulaire en mode sombre |
| `darkPrimaryColor` | `string \| null` | `null` | Remplace `primaryColor` en mode sombre |
| `lightLogoBg` | `string \| null` | `null` | Arrière-plan de la pastille du logo en mode clair (voir ci-dessous) |
| `darkLogoBg` | `string \| null` | `null` | Arrière-plan de la pastille du logo en mode sombre (voir ci-dessous) |

Les valeurs de couleur doivent être une couleur hexadécimale (`#rgb`, `#rrggbb`, `#rrggbbaa`) ou une expression `rgb()`/`rgba()`/`hsl()`/`hsla()` ; toute autre valeur est ignorée. Les couleurs propres à chaque mode sont injectées sous forme d'une règle `<style id="branding-theme-vars">` après les styles intégrés : les valeurs `light*` sur `:root:where(:not(.dark))`, de sorte qu'elles ne s'appliquent jamais en mode sombre ; les valeurs sombres sur `.dark` ; et `primaryColor` sur `:root`, puisqu'il s'agit de la couleur de base des deux modes. `:where()` n'ajoute aucune spécificité ; `customCssUrl` les remplace donc toutes.

### Pastille d'arrière-plan du logo {#logo-background-chip}

Si votre logo comporte des éléments blancs ou transparents, il peut disparaître sur la carte claire. Définissez `lightLogoBg` et/ou `darkLogoBg` pour afficher le logo dans une « pastille » arrondie, avec une marge intérieure et cette couleur d'arrière-plan :

```json
{
  "logoUrl": "/branding/logo.svg",
  "lightLogoBg": "#1c1e22",
  "darkLogoBg": "#1c1e22"
}
```

La pastille (un conteneur `data-auth="logo-chip"` piloté par la variable CSS `--auth-logo-bg`) ne reçoit sa marge intérieure et son arrière-plan que lorsqu'un arrière-plan de logo est configuré ; les locataires qui n'en définissent pas voient donc le logo directement sur la carte, exactement comme avant. Les deux champs sont indépendants : ne définissez que `lightLogoBg` pour placer le logo dans une pastille en mode clair et le laisser tel quel en mode sombre.

## Exemple Docker {#docker-example}

Montez vos fichiers de personnalisation dans le conteneur :

```bash
docker run -p 8080:8080 \
  -v ./my-branding/branding.json:/app/wwwroot/branding.json \
  -v ./my-branding/logo.svg:/app/wwwroot/branding/logo.svg \
  -v ./my-branding/custom.css:/app/wwwroot/branding/custom.css \
  -e Storage__ConnectionString="..." \
  -e Issuer="https://auth.example.com" \
  authagonal
```

Ou avec docker-compose :

```yaml
services:
  authagonal:
    build: .
    ports:
      - "8080:8080"
    volumes:
      - ./my-branding/branding.json:/app/wwwroot/branding.json
      - ./my-branding/assets:/app/wwwroot/branding
    environment:
      - Storage__ConnectionString=...
      - Issuer=https://auth.example.com
```

## CSS personnalisé {#custom-css}

L'option `customCssUrl` charge une feuille de style supplémentaire après les styles par défaut ; vos règles sont donc prioritaires. Elle sert à changer de police, à ajuster les espacements ou à restyler des éléments précis. L'URL doit être de même origine (les URL relatives comme `/branding/custom.css` conviennent) ; les feuilles de style d'une autre origine sont ignorées sans avertissement.

### Propriétés CSS personnalisées {#css-custom-properties}

L'interface de connexion expose plusieurs propriétés CSS personnalisées pour un contrôle fin :

| Propriété | Valeur par défaut | Description |
|---|---|---|
| `--brand-primary` | `#2563eb` | Couleur principale des boutons, des liens et des anneaux de focus |
| `--auth-bg` | `#f3f4f6` | Couleur d'arrière-plan de la page |
| `--auth-card-bg` | `#ffffff` | Couleur d'arrière-plan de la carte ou du formulaire |
| `--auth-logo-bg` | `transparent` | Arrière-plan de la pastille du logo (la marge intérieure de la pastille n'apparaît que lorsqu'un arrière-plan de logo est configuré) |
| `--auth-radius` | `0.5rem` | Rayon de bordure de la carte d'authentification |
| `--auth-font` | *(héritée ; pile de polices système)* | Famille de polices de la carte d'authentification |
| `--auth-heading` | `#111827` | Couleur du texte des titres |

Les variables de couleur ci-dessus correspondent directement à des champs de configuration (`primaryColor`, `lightBg`/`darkBg`, `lightCardBg`/`darkCardBg`, `lightLogoBg`/`darkLogoBg`) ; préférez donc la configuration pour les simples changements de couleur et réservez le CSS personnalisé au reste.

Redéfinissez-les dans votre CSS personnalisé :

```css
:root {
  --brand-primary: #059669;
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

L'interface de connexion utilise Tailwind CSS. Le CSS personnalisé peut cibler les éléments HTML standard et les classes utilitaires Tailwind. Les composants d'interface exportés (`Button`, `Input`, `Card`, `Alert`, etc.) utilisent Tailwind en interne.

## Mode sombre {#dark-mode}

La SPA de connexion est livrée avec les thèmes clair, sombre et **système**. Le sélecteur de thème est toujours visible dans la mise en page. Le choix de l'utilisateur est conservé dans `localStorage` sous la clé `auth-theme`.

### Fonctionnement {#how-it-works-1}

- **Par défaut** : tant que le visiteur n'a pas choisi de thème, l'option de personnalisation `darkMode` définit le thème par défaut : `"off"` (clair), `"auto"` (système, la valeur par défaut) ou `"force"` (sombre). Dès que le visiteur utilise le sélecteur, son choix l'emporte toujours.
- **Détection** : lorsque le thème est « système », la SPA observe `window.matchMedia('(prefers-color-scheme: dark)')` et réapplique automatiquement le thème lorsque la préférence du système d'exploitation change.
- **Application** : la SPA bascule une classe `.dark` sur `<html>`. La variante sombre de Tailwind (`&:where(.dark, .dark *)`) active les styles sombres compilés dans chaque composant.
- **Persistance** : les choix explicites « clair », « sombre » ou « système » sont conservés dans `localStorage`.

### Variables CSS {#css-variables}

Les valeurs claires sont déclarées sur `:root` ; les redéfinitions du mode sombre sont limitées à `.dark`, de sorte que la personnalisation du locataire dans `customCssUrl` est toujours prioritaire lorsqu'elle est fournie.

| Variable | Clair | Sombre |
|---|---|---|
| `--auth-bg` | `#f3f4f6` (ou `lightBg`) | `#030712` (ou `darkBg`) |
| `--auth-card-bg` | `#ffffff` (ou `lightCardBg`) | `#111827` (ou `darkCardBg`) |
| `--auth-heading` | `#111827` | `#f9fafb` |
| `--auth-logo-bg` | `transparent` (ou `lightLogoBg`) | `transparent` (ou `darkLogoBg`) |
| `--brand-primary` | `#2563eb` (ou `primaryColor`) | la valeur claire (ou `darkPrimaryColor`) |

### Désactivation ou redéfinition {#disabling-or-overriding}

La personnalisation du locataire l'emporte toujours. Pour imposer un seul thème, définissez vos propres valeurs dans `customCssUrl` :

```css
/* Force dark palette regardless of user choice */
:root {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
.dark {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

Pour supprimer complètement le sélecteur de thème, passez par le paquet npm, importez `AuthLayout` et effectuez le rendu sans le sélecteur, ou forkez la SPA.

### Attributs de données {#data-attributes}

Tous les éléments du formulaire de connexion portent des attributs `data-auth` pour le ciblage CSS et l'automatisation des tests :

| Attribut | Élément |
|---|---|
| `data-auth="page"` | Conteneur principal de la page |
| `data-auth="header"` | Section d'en-tête |
| `data-auth="logo-chip"` | Conteneur autour de l'image du logo (avec marge intérieure uniquement lorsqu'un arrière-plan de logo est défini) |
| `data-auth="logo"` | Image du logo |
| `data-auth="app-name"` | Titre portant le nom de l'application |
| `data-auth="welcome-title"` / `data-auth="welcome-subtitle"` | Les lignes facultatives `welcomeTitle` / `welcomeSubtitle` (présentes uniquement lorsqu'elles sont définies) |
| `data-auth="content"` | Zone de contenu principale |
| `data-auth="languages"` | Sélecteur de langue |
| `data-auth="language-trigger"` | Bouton d'ouverture du sélecteur de langue |
| `data-auth="theme-toggle"` | Sélecteur de thème clair/système/sombre |
| `data-auth="powered-by"` | Pied de page « Propulsé par Authagonal » |
| `data-auth="login-form"`, `"email-field"`, `"password-field"`, `"submit-button"` | Le formulaire de connexion et ses éléments (page de connexion uniquement) |

Ciblez-les dans votre CSS personnalisé :

```css
[data-auth="header"] {
  background: linear-gradient(135deg, #667eea, #764ba2);
}
```

### Exemple : arrière-plan et police personnalisés {#example-custom-background-and-font}

```css
/* custom.css */
body {
  font-family: 'Inter', sans-serif;
  background-color: #0f172a;
}
```

## Niveaux de personnalisation {#customization-tiers}

| Niveau | Ce que vous faites | Mises à jour |
|---|---|---|
| **Configuration seule** | Monter `branding.json` et le logo | Transparentes : mettez à jour l'image Docker et conservez vos montages |
| **Configuration + CSS** | Ajouter `customCssUrl` avec des redéfinitions de style | Identiques : les classes CSS sont stables |
| **Paquet npm** | `npm install @authagonal/login`, personnaliser `branding.json`, compiler dans `wwwroot/` | Possibles : `npm update` récupère les nouvelles versions |
| **Forker la SPA** | Cloner `login-app/`, modifier le code source, compiler votre propre version | L'interface vous appartient ; les mises à jour du serveur sont indépendantes |
| **Écrire la vôtre** | Créer un frontend entièrement personnalisé reposant sur l'API d'authentification | Contrôle total ; voir [API d'authentification](auth-api) pour le contrat |

Voir `demos/custom-server/` pour un exemple fonctionnel avec une personnalisation (thème vert, « Acme Corp »).

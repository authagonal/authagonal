---
layout: default
title: Backend-for-Frontend (BFF)
locale: fr
---

# Backend-for-Frontend (BFF)

Une SPA qui conserve un jeton d'accès ou d'actualisation dans un stockage accessible par JavaScript expose l'un comme l'autre aux attaques XSS. Le BFF est un **client OIDC confidentiel que vous hébergez sur votre propre backend**. Il exécute le flux code d'autorisation + PKCE côté serveur, conserve les jetons dans une session côté serveur et ne donne au navigateur qu'un cookie de session httpOnly. Les appels de la SPA vers vos API passent par le proxy du BFF, qui ajoute au passage le jeton d'accès de la session.

Il est livré en deux versions, qui parlent le même protocole :

| Paquet | Pour | Source |
|---|---|---|
| `Authagonal.Bff` (NuGet) | Hôtes ASP.NET Core | `src/Authagonal.Bff/` |
| `@authagonal/bff` (npm) | Express et Next.js (App Router) | `bff-lib/` |

Le BFF est un client confidentiel ordinaire de l'hôte d'authentification : il utilise la découverte OIDC et les points de terminaison d'autorisation, de jeton, de révocation et de fin de session ; il n'a donc besoin, côté hôte d'authentification, que d'un client enregistré.

## 1. Enregistrer un client BFF
{: id="1-register-a-bff-client"}

Le client doit être **confidentiel** (il possède un secret), exiger PKCE et être autorisé à utiliser `offline_access` si vous voulez l'actualisation côté serveur. Enregistrez :

- l'URI de redirection `https://app.example.com/bff/callback`
- l'URI de redirection après déconnexion `https://app.example.com/` (ainsi que `https://app.example.com/bff/logout-callback` si vous utilisez `returnUrl` à la déconnexion ; voir [Déconnexion](#logout))

Pour une « déconnexion partout » à l'échelle du sujet via la [déconnexion back-channel](index#key-features), enregistrez le client avec `BackChannelLogoutSessionRequired = false`. Le BFF accepte les jetons de déconnexion portant `sid` ou seulement `sub`.

## 2. Le brancher (.NET)
{: id="2-wire-it-up-net"}

```csharp
builder.Services.AddAuthagonalBff(o =>
{
    o.Authority    = "https://auth.example.com";
    o.ClientId     = builder.Configuration["Bff:ClientId"]!;
    o.ClientSecret = builder.Configuration["Bff:ClientSecret"]!;
    o.Scope        = ["openid", "profile", "email", "offline_access"];
    o.PostLogoutRedirectUri = "https://app.example.com/";
});

var app = builder.Build();
app.UseForwardedHeaders();   // required behind a reverse proxy or ingress
app.MapAuthagonalBff();
app.MapFallbackToFile("index.html");
app.Run();
```

`UseForwardedHeaders` est important : derrière un proxy qui termine TLS, le BFF voit du http simple ; sans cet appel, le cookie de session `__Host-` est écrit sans `Secure` et les navigateurs l'ignorent. Voir [Installation](installation#production-security-checklist) pour déclarer le proxy.

### Node (Express) {#node-express}

```ts
import { authagonalBff } from '@authagonal/bff/express';

app.set('trust proxy', 1);
app.use(authagonalBff({
  authority: 'https://auth.example.com',
  clientId: process.env.BFF_CLIENT_ID!,
  clientSecret: process.env.BFF_CLIENT_SECRET!,
  scope: ['openid', 'profile', 'email', 'offline_access'],
  cookieSecret: process.env.BFF_COOKIE_SECRET!,   // encrypts the session cookie
  postLogoutRedirectUri: 'https://app.example.com/',
}));
```

Pour Next.js, utilisez `createBffRoute` depuis `@authagonal/bff/next` dans `app/bff/[...bff]/route.ts`. Voir `bff-lib/README.md` pour les deux.

## Points de terminaison {#endpoints}

Montés sous `BasePath` (`/bff` par défaut).

| Route | Rôle |
|---|---|
| `GET /bff/login?returnUrl=/` | Lance la connexion : définit un cookie de corrélation propre à cette connexion et redirige vers `/connect/authorize` avec PKCE (`S256`), `state` et `nonce`. |
| `GET /bff/callback` | L'URI de redirection OIDC (`CallbackPath`). Échange le code et crée la session. |
| `GET /bff/user` | `{ isAuthenticated, claims, sessionExpiresAt }`. Exige l'en-tête anti-falsification. Toujours `Cache-Control: no-store`. |
| `GET\|POST /bff/logout` | Met fin à la session localement et auprès de l'hôte d'authentification. Un `POST` exige l'en-tête anti-falsification ; un `GET` est une simple navigation. |
| `GET /bff/logout-callback` | Page d'arrivée de l'aller-retour de fin de session lorsque la déconnexion a reçu un `returnUrl`. |
| `POST /bff/backchannel-logout` | Récepteur de serveur à serveur pour la déconnexion back-channel OIDC. Authentifié par le jeton de déconnexion signé ; il n'exige donc pas d'en-tête CSRF. |
| `GET /bff/ws-ticket` | À activer explicitement (`WsTicketsEnabled`), .NET uniquement. Voir [Authentification WebSocket](websocket-auth). |
| `GET /bff/token?resource=...` | À activer explicitement (`TokenEndpointEnabled`), .NET uniquement. Voir [Jetons échangés pour une autre origine](#exchanged-tokens-for-another-origin). |
| `ANY /bff/api/**` | Le proxy qui injecte le jeton. N'est mappé que lorsque `Upstreams` n'est pas vide. |

`claims` sur `/bff/user` est une table plate de chaînes contenant les revendications de l'id_token, hors mécanique de protocole (`iss`, `aud`, `exp`, `iat`, `nbf`, `nonce`, `at_hash`, `c_hash`, `s_hash`, `azp`, `jti`, `sid`, `auth_time`, `acr`, `amr`, `typ`). Les revendications de type tableau, comme `roles` et `groups`, sont jointes par des espaces. Les revendications sont relues depuis chaque id_token actualisé ; un rôle accordé après la connexion parvient donc à la SPA à l'actualisation suivante, et non à la connexion suivante.

## Depuis le navigateur {#from-the-browser}

Chaque appel autre qu'une navigation porte un en-tête statique, qui protège contre le CSRF en complément de `SameSite=Lax`. Toute valeur est acceptée ; seule sa présence est vérifiée.

```js
const me = await fetch('/bff/user', { headers: { 'X-Authagonal-Bff': '1' } }).then(r => r.json());
if (!me.isAuthenticated) location.href = '/bff/login?returnUrl=' + encodeURIComponent(location.pathname);
```

Connectez et déconnectez l'utilisateur par **navigation** (`location.href = '/bff/login'`), et non avec `fetch`. Le nom de l'en-tête est défini par `AntiForgeryHeader`.

## Le proxy {#the-proxy}

Configurez des services amont, et la SPA appelle `/bff/api/<prefix>/...` :

```csharp
o.Upstreams.Add(new BffUpstream
{
    Prefix = "/orders",
    TargetBaseUrl = "https://api.internal.example.com",
});
```

Le proxy exige l'en-tête anti-falsification et une session active, actualise le jeton d'accès s'il se trouve à moins de `RefreshThresholdSeconds` de son expiration, relaie la requête avec `Authorization: Bearer` et renvoie la réponse en flux continu. Le cookie de session n'est jamais relayé. Les en-têtes entrants `X-Forwarded-*`, `Forwarded` et `X-Real-IP` sont supprimés puis rétablis à partir de l'état propre du BFF, de sorte qu'un script de la SPA ne peut pas se porter garant d'une IP cliente ou d'un schéma. Les redirections de l'amont sont transmises au navigateur au lieu d'être suivies.

Pour chaque amont (`BffUpstream`) :

| Propriété | Signification |
|---|---|
| `Prefix` | Chemin après `/bff/api` qui sélectionne cet amont. |
| `TargetBaseUrl` | Destination vers laquelle les requêtes correspondantes sont relayées. |
| `StripPrefix` | Retire le préfixe correspondant avant de l'ajouter à la cible. Permet à un même BFF de desservir plusieurs backends partageant un espace de chemins. |
| `RequiredAuthority` | Paires `"type:action"`. Le proxy vérifie les `authorization_details` RFC 9396 du jeton sortant et renvoie 403 à moins que chaque paire ne soit autorisée. Voir [Authentification agentique](agentic-auth). |
| `AuthorityLocation` | La racine `locations` sous laquelle cet amont est connu, lorsqu'elle diffère de `TargetBaseUrl`. |
| `StrictAuthority` | Refuse l'appel lorsqu'un octroi porte une contrainte que le proxy ne peut pas évaluer, au lieu de la laisser passer. |

Options associées : `AllowAnonymousProxyRequests` relaie une requête sans session (ou dont l'actualisation a été rejetée) sans en-tête `Authorization` au lieu de répondre 401, pour les API qui décident par elles-mêmes. Une route soumise à `RequiredAuthority` n'est jamais anonyme. `ExchangeRoutes` associe des routes du proxy à un [échange RFC 8693](agentic-auth), de sorte que l'amont reçoit un jeton aux droits réduits et lié au contexte au lieu du jeton principal de la session : chaque route a un `PathPattern` comportant exactement un espace réservé (la seule contrainte prise en charge est `:guid`), le segment capturé est envoyé comme paramètre de l'échange, et un échange refusé donne un 403 (un échange qui [n'a pas pu être mené à bien](#exchange-failures) donne un 503). Une contrainte inconnue fait échouer le démarrage plutôt que de relayer silencieusement le jeton aux droits plus larges.

## Lorsque le fournisseur d'identité est indisponible {#when-the-identity-provider-is-unavailable}

Une session ne prend fin à l'actualisation que lorsque le point de terminaison de jeton répond par un 4xx dont l'`error` OAuth est `invalid_grant` ([RFC 6749 §5.2](https://www.rfc-editor.org/rfc/rfc6749#section-5.2)). Tout le reste (un 5xx, un 408, un 429 ou un autre 4xx, `invalid_client` et `unauthorized_client` compris, une panne réseau, DNS ou TLS, un délai dépassé, un corps qui n'est pas du JSON) conserve la session, et un refus qui nomme une `error` est journalisé en avertissement avec ce code. Il est voulu que les sessions d'un client désactivé restent ainsi connectées, même s'il n'obtient plus de nouvelles connexions. L'actualisation commence `RefreshThresholdSeconds` avant l'expiration ; le jeton d'accès courant continue donc d'être utilisé jusqu'à ce qu'il expire réellement. Ensuite :

| Chemin | Réponse |
| --- | --- |
| `/bff/user` | 200, `isAuthenticated: true`, les revendications conservées dans la session. Aucun jeton ne sort par cette route. |
| `/bff/api/**` | 503 avec `Retry-After`, y compris avec `AllowAnonymousProxyRequests`. Le jeton expiré n'est jamais relayé. |
| `/bff/ws-ticket`, `/bff/token` (.NET) | 503 avec `Retry-After`. |
| `/bff/logout` | Déconnecte comme d'habitude : la session est supprimée et le cookie effacé. La révocation est tentée deux fois, et la déconnexion l'attend au plus 2 secondes. Si l'`end_session_endpoint` ne peut pas être consulté, la réponse est celle donnée pour un fournisseur qui n'en a pas : la session propre du fournisseur subsiste donc. |

Hormis la déconnexion, le cookie de session n'est touché dans aucun cas, et le plafond de durée de vie propre à la session s'applique toujours : une session expirée est déconnectée, que le fournisseur soit disponible ou non. Après un échec, un processus ne réessaie pas la même session pendant 5 secondes ou, lorsqu'un 429 ou un 503 porte `Retry-After`, jusqu'à cette échéance, dans la limite de 60 secondes. Un 503 qui indique moins de 5 secondes est suivi, jusqu'à un minimum de 1 seconde, afin qu'une nouvelle tentative encore dans la fenêtre de grâce de réutilisation du serveur ne soit pas retenue au-delà de celle-ci ; un 429 qui indique moins attend tout de même 5 secondes.

Un document de découverte mis en cache reste utilisé lorsque sa nouvelle récupération échoue ou renvoie un document qui ne passe pas les contrôles d'émetteur et de https. Après une récupération échouée, la tentative suivante attend 5 secondes. Après un document refusé, Node attend lui aussi 5 secondes ; .NET redemande immédiatement, puis au plus toutes les 5 minutes jusqu'à ce qu'un document passe. Un cas diffère en .NET : un document récupéré de nouveau avec un `jwks_uri` en `http` sous une autorité en `https` compte comme une récupération échouée, et non comme un document refusé. Un `revocation_endpoint` qui n'est pas en `https` sous une autorité en `https` ne fait pas refuser le document : seul ce point de terminaison est ignoré, avec un avertissement qui le nomme, et la déconnexion ne révoque alors rien auprès du fournisseur.

Un `ITokenClient` personnalisé choisit de quel côté tombe un échec : levez `BffTokenException(message, statusCode, error)`. Le constructeur qui ne prend qu'un message est interprété comme un octroi rejeté et met fin à la session. Un hôte Node qui appelle lui-même `RefreshCoordinator.ensureFresh` doit gérer `BffRefreshUnavailableError`.

## Lorsqu'une actualisation est interrompue {#when-a-refresh-is-interrupted}

Un jeton d'actualisation est soumis à rotation : l'échanger le consomme. Une fois que le BFF en a envoyé un, le résultat est donc acheminé jusqu'au stockage de sessions :

- L'actualisation ne s'arrête pas lorsque la requête qui l'a lancée est abandonnée.
- Les requêtes attendent l'appel de jeton 10 secondes. Passé ce délai, elles obtiennent le jeton d'accès courant tant qu'il est valide, sinon un 503 avec `Retry-After`, et l'appel se poursuit sans elles : sa réponse est enregistrée comme une réponse rapide, et l'instance ne lance entre-temps aucun second échange pour la session.
- L'appel de jeton lui-même est abandonné après 60 secondes, même si le `HttpClient` permet plus long (un délai d'expiration plus court du `HttpClient` ou de `fetch` s'applique toujours). Un `ITokenClient.RefreshAsync` personnalisé devrait respecter son jeton d'annulation : un résultat qui arrive après les 60 secondes est rejeté.
- L'arrêt du processus peut encore faire perdre une actualisation. Un hôte .NET qui s'arrête laisse se terminer les requêtes encore en attente, mais n'attend pas un appel de jeton dont toutes les requêtes ont reçu leur réponse. Dans Node, un processus qui se termine perd l'appel ; `server.close()` sans `process.exit` le laisse aboutir. Sur un hôte qui suspend ou arrête une fonction une fois sa réponse envoyée (hébergement serverless de l'adaptateur Next.js), un appel de jeton qui survit à ses requêtes peut ne pas aboutir ou ne pas être enregistré. L'actualisation qui suit une actualisation perdue présente un jeton déjà consommé.
- Une écriture de session échouée est retentée. Si elle échoue encore, les nouveaux jetons sont conservés en mémoire (au plus 1000 sessions, pendant au plus 10 minutes) et écrits par une requête ultérieure qui atteint la même instance. Une autre instance ne peut pas les voir, et une instance qui s'arrête les perd ; dans les deux cas, l'actualisation suivante présente un jeton déjà consommé.
- Une session déconnectée via `/bff/logout` sur la même instance pendant que son actualisation était en cours n'est pas réécrite. Les autres suppressions sont traitées ci-dessous.

`IBffSessionStore.SetAsync` crée aussi bien qu'il remplace ; le BFF lit donc la session juste avant de l'écrire. Entre ces deux appels, une suppression faite par une autre instance peut encore être écrasée. Un verrou inter-réplicas rend cela moins probable pour `/bff/logout`, sans l'exclure : la déconnexion attend le verrou 5 secondes puis supprime la session quand même, de sorte qu'une écriture de session en cours à ce moment peut faire réapparaître la session, tout comme une écriture qui se bloque plus de 3 secondes et arrive après la libération du verrou. La déconnexion back-channel ne prend pas le verrou ; sa suppression peut donc être écrasée par n'importe quelle instance ; les marqueurs d'arrêt (kill markers) du stockage .NET par défaut couvrent ce cas. Seul un stockage qui refuse une écriture pour une session supprimée exclut tout cela ; un stockage qui respecte le jeton d'annulation (.NET) ou annule lui-même une écriture dans les 3 secondes le rend moins probable.

## Déconnexion {#logout}

`/bff/logout` révoque le jeton d'actualisation de la session (au mieux), supprime la session, efface le cookie et redirige vers le point de terminaison de fin de session de l'hôte d'authentification avec l'`id_token_hint` de la session. En l'absence de session, il n'y a rien à terminer auprès de l'hôte d'authentification ; il redirige donc directement vers `PostLogoutRedirectUri`. Avec un `returnUrl`, l'hôte d'authentification redirige vers `/bff/logout-callback`, qui revalide la cible au regard de `ReturnUrlAllowlist` et y redirige. Enregistrez ce rappel comme URI de redirection après déconnexion pour le client. Une révocation à laquelle l'hôte d'authentification répond par un 5xx ou un 429, ou ne répond pas, est tentée une seconde fois ; si elle échoue encore, un avertissement sans le jeton est journalisé. La seconde tentative a lieu 500 ms après la première, ou après le `Retry-After` d'un 429 ou d'un 503 lorsque celui-ci est plus long ; lorsque `Retry-After` demande plus que ce qu'il reste des 2 secondes ci-dessous, il n'y a pas de seconde tentative et l'avertissement est journalisé aussitôt. Tout autre refus (un 400 ou un 401, pour un secret client erroné par exemple) n'est pas renvoyé : un avertissement avec le code d'état est journalisé, et le jeton n'est pas révoqué. La déconnexion attend la révocation au plus 2 secondes ; une seconde tentative encore en cours à ce moment se poursuit après la réponse.

La déconnexion back-channel supprime les sessions côté serveur : par `sid` lorsque le jeton de déconnexion en porte un, sinon toutes les sessions du `sub`. Les suppressions sont limitées au locataire dont l'émetteur a signé le jeton, car `sub` n'est unique qu'au sein d'un émetteur. Le jeton de déconnexion doit porter `iat` et être récent.

## Référence des options (.NET) {#options-reference-net}

| Option | Valeur par défaut | Remarques |
|---|---|---|
| `Authority`, `ClientId`, `ClientSecret` | obligatoire | Non obligatoires lorsque `TenantQueryParam` est défini. |
| `Scope` | `openid profile offline_access` | `offline_access` active l'actualisation. |
| `BasePath` | `/bff` | |
| `CallbackPath` | `/bff/callback` | Doit être égal à l'URI de redirection enregistrée. |
| `CookieName` | `__Host-agbff` | Le préfixe `__Host-` impose Secure, `Path=/` et l'absence de Domain ; il exige donc https. Redéfinissez-le pour le développement local en http. |
| `SessionLifetime` | 8 heures | Plafond absolu, quelles que soient les actualisations. |
| `PersistentCookie` | `false` | Lorsqu'il vaut true, le cookie reçoit un `Max-Age` borné par `SessionLifetime` et survit au redémarrage du navigateur (« rester connecté »). La déconnexion back-channel met toujours fin à la session. |
| `CorrelationLifetime` | 30 minutes | Durée maximale d'une connexion entre `/bff/login` et le rappel. Couvre l'inscription, l'e-mail de vérification et la connexion. |
| `RefreshThresholdSeconds` | 60 | |
| `ReturnUrlAllowlist` | vide | Origines qu'un `returnUrl` non relatif peut cibler. Les chemins relatifs sont toujours autorisés ; toute autre valeur devient `/`. |
| `LoginPassthroughParams` | vide | Noms de paramètres de requête recopiés de `/bff/login` vers `/connect/authorize` (par exemple `idp_hint`). Les paramètres standard l'emportent toujours. |
| `AntiForgeryHeader` | `X-Authagonal-Bff` | |
| `PostLogoutRedirectUri` | aucune | |
| `WsTicketsEnabled`, `WsTicketLifetime`, `TicketExchangeParams` | désactivé, 30 s, vide | Voir [Authentification WebSocket](websocket-auth). |
| `TokenEndpointEnabled`, `TokenEndpointResources`, `TokenEndpointExchangeParams` | désactivé, vide, vide | L'activer sans ressource fait échouer le démarrage. |
| `Upstreams`, `ExchangeRoutes`, `AllowAnonymousProxyRequests` | vide, vide, `false` | Voir [Le proxy](#the-proxy). |
| `TenantQueryParam` | aucune | Mode multi-locataire, décrit ci-dessous. |

Seul le mode `Store` de `SessionMode` est implémenté ; `Stateless` est réservé et fait échouer le démarrage.

Le paquet Node accepte les équivalents en camelCase de `authority`, `clientId`, `clientSecret`, `scope`, `basePath`, `callbackPath`, `cookieName`, `refreshThresholdSeconds`, `returnUrlAllowlist`, `postLogoutRedirectUri`, `antiForgeryHeader`, `sessionLifetimeSeconds`, `upstreams` et `tenantQueryParam`, ainsi que `cookieSecret`, `sessionStore`, `cookieProtector`, `tenantResolver` et `clientIp`. Il ne dispose ni du point de terminaison ws-ticket ni du point de terminaison de jeton.

## Sessions et exécution de plusieurs instances {#sessions-and-running-more-than-one-instance}

Les sessions sont stockées via `IBffSessionStore`. Par défaut, il s'agit de `IDistributedCache`, en mémoire à moins que vous n'enregistriez un véritable cache (Redis, par exemple) **avant** `AddAuthagonalBff`.

Un cache partagé ne suffit pas à lui seul. L'actualisation à exécution unique (single-flight) est propre à chaque processus, alors que la session et son jeton d'actualisation tournant résident dans le cache partagé. Deux réplicas peuvent lire la même session, constater tous deux qu'elle doit être actualisée et échanger tous deux le même jeton d'actualisation. L'hôte d'authentification interprète le second échange comme le rejeu d'un jeton volé et révoque toute la famille d'octrois, ce qui déconnecte l'utilisateur partout. Fournissez un verrou inter-réplicas de l'une des deux manières suivantes :

- **Enregistrez un `ILeaseProvider`** (quel que soit le backend). Les fournisseurs Azure, AWS et SQL en fournissent un via `AddAuthagonalClustering`. Voir [Mise à l'échelle](scaling).
- **Implémentez `IBffRefreshLockStore` sur votre stockage de sessions** (`TryAcquireRefreshLockAsync(sessionId, ttl)` et `ReleaseRefreshLockAsync`). Il s'agit d'une écriture conditionnelle avec durée de vie, par exemple `SET NX PX` sur Redis. Le stockage par défaut ne peut pas l'offrir, car `IDistributedCache` ne propose pas d'écriture conditionnée à l'absence de la clé. Le stockage de sessions Node comporte l'équivalent, `acquireRefreshLock` / `releaseRefreshLock`.

Le verrou est détenu pendant toute l'actualisation. Un bail `ILeaseProvider` est pris pour 30 secondes et renouvelé toutes les 10. `IBffRefreshLockStore` et le verrou Node ne peuvent pas être prolongés ; ils sont donc demandés pour 90 secondes (30 pour une déconnexion). Un verrou laissé derrière, par une instance qui meurt en le détenant ou par une libération qui échoue, retarde la prochaine actualisation de cette session de 30 secondes au plus avec un bail et de 90 avec les deux autres, sur une instance dont la libération a échoué autant que sur les autres ; les requêtes obtiennent entre-temps le jeton d'accès courant, ou un 503 une fois qu'il a expiré. Une instance qui détient de nouveaux jetons qu'elle n'a pas pu écrire continue de les servir tant que leur jeton d'accès reste valable, sans attendre le verrou. Un verrou accordé à une requête qui avait déjà été abandonnée est libéré à l'arrivée de la réponse.

Sans l'un ni l'autre, le déploiement repose sur `Auth:RefreshTokenReuseGraceSeconds` de l'hôte d'authentification, qui vaut 0 (strict) par défaut dans l'hôte Server. Le BFF journalise un avertissement au démarrage lorsque le stockage de sessions semble partagé et qu'aucun verrou n'est présent.

Un bail `ILeaseProvider` porte le nom du locataire suivi du SHA-256 de l'identifiant de session (`bff-refresh:<tenant>:<sha256>`) ; les versions précédentes utilisaient l'identifiant de session lui-même. Pendant une mise à niveau progressive, les anciennes et les nouvelles instances prennent donc des baux différents et ne s'excluent pas. Si une de chaque actualise la même session en même temps, les deux échangent le même jeton d'actualisation. Avec `Auth:RefreshTokenReuseGraceSeconds` à 0 (valeur par défaut de l'hôte Server), l'hôte d'authentification considère le second échange comme un rejeu : il révoque les jetons qu'il a émis à ce client pour cet utilisateur, et le BFF déconnecte la session. Avec une fenêtre de grâce, la seconde requête reçoit les jetons émis à la première. Définissez-en une le temps de la mise à niveau, ou arrêtez les anciennes instances avant de démarrer les nouvelles. `IBffRefreshLockStore` et le verrou Node sont inchangés. Une fois qu'aucune ancienne instance ne tourne, les baux portant les anciens noms peuvent être supprimés ; ces noms contiennent des identifiants de session.

Un `IBffSessionStore` personnalisé doit respecter l'argument `tenantKey` de `RemoveBySidAsync` et `RemoveBySubjectAsync`. Les autres points d'extension sont `ICookieProtector` (par défaut : ASP.NET Data Protection) et `ITokenClient`.

## Plusieurs locataires depuis un seul BFF {#many-tenants-from-one-bff}

Définissez `TenantQueryParam` (par exemple `"slug"`) et enregistrez un `IBffTenantResolver`. `/bff/login?slug=acme` résout la `BffTenantConfig` du locataire (autorité, identifiant client, secret, scope), la clé est stockée dans la session afin que les requêtes suivantes la résolvent de nouveau, et la déconnexion back-channel résout le locataire à partir de l'`iss` du jeton via `ResolveByIssuerAsync`. Lorsque `TenantQueryParam` n'est pas défini, le BFF est mono-locataire et les options statiques sont utilisées.

## Jetons échangés pour une autre origine {#exchanged-tokens-for-another-origin}

Le modèle à cookie ne permet pas d'atteindre un serveur de ressources situé sur une autre origine (par exemple une application en iframe que la SPA intègre). `TokenEndpointEnabled` ajoute `GET /bff/token?resource=<audience>`, qui renvoie `{ accessToken, expiresInSeconds }` pour un jeton **échangé** selon la RFC 8693 : destiné à une seule ressource de `TokenEndpointResources` (toute autre valeur donne un 400 `resource_not_allowed`), lié aux éventuelles valeurs `TokenEndpointExchangeParams` présentes dans la requête, et de courte durée. Le navigateur ne reçoit jamais le jeton principal de la session et ne doit conserver le jeton échangé qu'en mémoire. Le client du locataire a besoin de l'octroi d'échange de jetons et doit déclarer les ressources comme ses audiences. Un échange refusé donne un 403.

### Échecs d'échange {#exchange-failures}

Ceci vaut pour les `ExchangeRoutes` du proxy, `/bff/ws-ticket` et `/bff/token`. Un 5xx, un 408 ou un 429 du point de terminaison de jeton, une panne réseau, un délai dépassé ou un corps 2xx illisible reçoit pour réponse un 503 avec `Retry-After`, et la session est conservée. Toute autre réponse (tout autre 4xx, quelle que soit son `error`, et la `BffTokenException` ne portant qu'un message d'un `ITokenClient` personnalisé) donne un 403, journalisé au niveau Warning avec le statut et le code d'erreur. Aucune des deux n'est mise en cache.

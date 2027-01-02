---
layout: default
title: Backend-for-Frontend (BFF)
locale: es
---

# Backend-for-Frontend (BFF)

Una SPA de navegador que guarda un token de acceso o de actualización en un almacenamiento accesible desde JavaScript expone ambos a XSS. El BFF es un **cliente OIDC confidencial que usted aloja en su propio backend**. Ejecuta el flujo de código de autorización + PKCE en el servidor, guarda los tokens en una sesión del lado del servidor y no entrega al navegador nada más que una cookie de sesión httpOnly. Las llamadas de la SPA a sus API pasan por el proxy del BFF, que adjunta el token de acceso de la sesión a la salida.

Se distribuye en dos paquetes que hablan el mismo protocolo:

| Paquete | Para | Código fuente |
|---|---|---|
| `Authagonal.Bff` (NuGet) | Hosts de ASP.NET Core | `src/Authagonal.Bff/` |
| `@authagonal/bff` (npm) | Express y Next.js (App Router) | `bff-lib/` |

El BFF es un cliente confidencial corriente del host de autenticación: usa el descubrimiento OIDC y los endpoints de autorización, token, revocación y fin de sesión, de modo que lo único que necesita del host de autenticación es un cliente registrado.

## 1. Registrar un cliente BFF
{: id="1-register-a-bff-client"}

El cliente debe ser **confidencial** (tiene un secreto), exigir PKCE y tener permitido `offline_access` si desea la renovación en el servidor. Registre:

- el URI de redirección `https://app.example.com/bff/callback`
- el URI de redirección posterior al cierre de sesión `https://app.example.com/` (y `https://app.example.com/bff/logout-callback` si usa `returnUrl` al cerrar sesión; consulte [Cierre de sesión](#logout))

Para un «cerrar sesión en todas partes» a nivel de sujeto mediante [cierre de sesión por back-channel (canal de retorno)](index#key-features), registre el cliente con `BackChannelLogoutSessionRequired = false`. El BFF acepta tokens de cierre de sesión que llevan `sid` o solo `sub`.

## 2. Conectarlo (.NET)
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

`UseForwardedHeaders` es importante: detrás de un proxy que termina TLS, el BFF ve http sin cifrar, así que sin él la cookie de sesión `__Host-` se escribe sin `Secure` y los navegadores la descartan. Consulte [Instalación](installation#production-security-checklist) para declarar el proxy.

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

Para Next.js, use `createBffRoute` de `@authagonal/bff/next` en `app/bff/[...bff]/route.ts`. Consulte `bff-lib/README.md` para ambos.

## Endpoints {#endpoints}

Montados bajo `BasePath` (por defecto `/bff`).

| Ruta | Propósito |
|---|---|
| `GET /bff/login?returnUrl=/` | Inicia el inicio de sesión: establece una cookie de correlación por inicio de sesión y redirige a `/connect/authorize` con PKCE (`S256`), `state` y `nonce`. |
| `GET /bff/callback` | El URI de redirección OIDC (`CallbackPath`). Canjea el código y crea la sesión. |
| `GET /bff/user` | `{ isAuthenticated, claims, sessionExpiresAt }`. Requiere el encabezado antifalsificación. Siempre `Cache-Control: no-store`. |
| `GET\|POST /bff/logout` | Finaliza la sesión localmente y en el host de autenticación. Un `POST` requiere el encabezado antifalsificación; un `GET` es una navegación simple. |
| `GET /bff/logout-callback` | Página de llegada del viaje de ida y vuelta de fin de sesión cuando el cierre de sesión recibió un `returnUrl`. |
| `POST /bff/backchannel-logout` | Consumidor de servidor a servidor del cierre de sesión OIDC por back-channel. Se autentica mediante el token de cierre de sesión firmado, por lo que no lleva encabezado CSRF. |
| `GET /bff/ws-ticket` | Opcional (`WsTicketsEnabled`), solo .NET. Consulte [Autenticación de WebSocket](websocket-auth). |
| `GET /bff/token?resource=...` | Opcional (`TokenEndpointEnabled`), solo .NET. Consulte [Tokens intercambiados para otro origen](#exchanged-tokens-for-another-origin). |
| `ANY /bff/api/**` | El proxy que inyecta tokens. Solo se asigna cuando `Upstreams` no está vacío. |

`claims` en `/bff/user` es un mapa plano de cadenas con los claims del id_token, sin la maquinaria del protocolo (`iss`, `aud`, `exp`, `iat`, `nbf`, `nonce`, `at_hash`, `c_hash`, `s_hash`, `azp`, `jti`, `sid`, `auth_time`, `acr`, `amr`, `typ`). Los claims de tipo arreglo, como `roles` y `groups`, se unen con espacios. Los claims se vuelven a leer de cada id_token renovado, de modo que un rol concedido después del inicio de sesión llega a la SPA en la siguiente renovación y no en el siguiente inicio de sesión.

## Desde el navegador {#from-the-browser}

Toda llamada que no sea una navegación lleva un encabezado estático, que protege contra CSRF junto con `SameSite=Lax`. Se acepta cualquier valor; solo se comprueba su presencia.

```js
const me = await fetch('/bff/user', { headers: { 'X-Authagonal-Bff': '1' } }).then(r => r.json());
if (!me.isAuthenticated) location.href = '/bff/login?returnUrl=' + encodeURIComponent(location.pathname);
```

Inicie y cierre sesión **navegando** (`location.href = '/bff/login'`), no con `fetch`. El nombre del encabezado es `AntiForgeryHeader`.

## El proxy {#the-proxy}

Configure los upstreams y la SPA llama a `/bff/api/<prefix>/...`:

```csharp
o.Upstreams.Add(new BffUpstream
{
    Prefix = "/orders",
    TargetBaseUrl = "https://api.internal.example.com",
});
```

El proxy exige el encabezado antifalsificación y una sesión activa, renueva el token de acceso si le quedan menos de `RefreshThresholdSeconds` para caducar, reenvía la solicitud con `Authorization: Bearer` y devuelve la respuesta en streaming. La cookie de sesión nunca se reenvía. Los encabezados entrantes `X-Forwarded-*`, `Forwarded` y `X-Real-IP` se eliminan y se vuelven a establecer a partir del estado propio del BFF, de modo que un script de la SPA no puede avalar una IP de cliente ni un esquema. Las redirecciones del upstream se transmiten al navegador en lugar de seguirse.

Por upstream (`BffUpstream`):

| Propiedad | Significado |
|---|---|
| `Prefix` | Ruta después de `/bff/api` que selecciona este upstream. |
| `TargetBaseUrl` | Adónde se reenvían las solicitudes que coinciden. |
| `StripPrefix` | Elimina el prefijo coincidente antes de añadir la ruta al destino. Permite que un BFF reparta el tráfico entre varios backends que comparten un espacio de nombres de rutas. |
| `RequiredAuthority` | Pares `"type:action"`. El proxy comprueba el `authorization_details` de RFC 9396 del token saliente y devuelve 403 a menos que se permitan todos los pares. Consulte [Autenticación agéntica](agentic-auth). |
| `AuthorityLocation` | La raíz de `locations` con la que se conoce este upstream, cuando difiere de `TargetBaseUrl`. |
| `StrictAuthority` | Rechaza la llamada cuando una concesión lleva una restricción que el proxy no puede evaluar, en lugar de dejarla pasar. |

Opciones relacionadas: `AllowAnonymousProxyRequests` reenvía una solicitud sin sesión (o con una cuya renovación se ha rechazado) sin encabezado `Authorization` en lugar de responder 401, para las API que deciden por sí mismas. Una ruta protegida por `RequiredAuthority` nunca es anónima. `ExchangeRoutes` vincula rutas del proxy a un [intercambio RFC 8693](agentic-auth), de modo que el upstream recibe un token de alcance reducido y ligado al contexto en lugar del token principal de la sesión: cada ruta tiene un `PathPattern` con exactamente un marcador de posición (la única restricción admitida es `:guid`), el segmento capturado se envía como parámetro del intercambio y un intercambio denegado produce un 403 (uno que [no se pudo completar](#exchange-failures) produce un 503). Una restricción desconocida falla al arrancar en lugar de reenviar silenciosamente el token más amplio.

## Cuando el proveedor de identidad no está disponible {#when-the-identity-provider-is-unavailable}

Una sesión termina al renovar solo cuando el endpoint de token responde con un 4xx cuyo `error` de OAuth es `invalid_grant` ([RFC 6749 §5.2](https://www.rfc-editor.org/rfc/rfc6749#section-5.2)). Cualquier otra cosa (un 5xx, 408, 429 u otro 4xx, `invalid_client` y `unauthorized_client` incluidos, un fallo de red, DNS o TLS, un tiempo de espera agotado, un cuerpo que no es JSON) conserva la sesión, y un rechazo que nombra un `error` se registra como advertencia con ese código. Es intencionado que las sesiones de un cliente desactivado sigan así iniciadas, aunque no obtenga nuevos inicios de sesión. La renovación empieza `RefreshThresholdSeconds` antes de la caducidad, así que el token de acceso actual sigue usándose hasta que caduca de verdad. Después de eso:

| Ruta | Respuesta |
| --- | --- |
| `/bff/user` | 200, `isAuthenticated: true`, los claims que guarda la sesión. Ningún token sale por esta ruta. |
| `/bff/api/**` | 503 con `Retry-After`, también con `AllowAnonymousProxyRequests`. El token caducado nunca se reenvía. |
| `/bff/ws-ticket`, `/bff/token` (.NET) | 503 con `Retry-After`. |
| `/bff/logout` | Cierra la sesión como de costumbre: se elimina la sesión y se borra la cookie. La revocación se intenta dos veces, y el cierre de sesión espera por ella como máximo 2 segundos. Si el `end_session_endpoint` no se puede consultar, la respuesta es la de un proveedor que no tiene ninguno, así que la propia sesión del proveedor permanece. |

Salvo en el cierre de sesión, la cookie de sesión no se toca en ningún caso, y el tope de vida de la propia sesión sigue aplicándose: una sesión caducada se cierra tanto si el proveedor está disponible como si no. Tras un fallo, un mismo proceso no reintenta la misma sesión durante 5 segundos o, cuando un 429 o un 503 lleva `Retry-After`, hasta ese momento, con un máximo de 60 segundos. Un 503 que indica menos de 5 segundos se respeta, hasta un mínimo de 1 segundo, para que un reintento que aún está dentro de la ventana de gracia de reutilización del servidor no se retenga más allá de ella; un 429 que indica menos sigue esperando 5.

Un documento de descubrimiento almacenado en caché sigue usándose cuando falla su nueva obtención, o cuando esta devuelve un documento que no supera las comprobaciones de emisor y https. Tras una obtención fallida, el siguiente intento espera 5 segundos. Tras un documento rechazado, Node también espera 5 segundos; .NET vuelve a pedirlo de inmediato y después como máximo cada 5 minutos hasta que un documento supere las comprobaciones. Un caso es distinto en .NET: un documento obtenido de nuevo con un `jwks_uri` `http` bajo una autoridad `https` cuenta como una obtención fallida, no como un documento rechazado. Un `revocation_endpoint` que no sea `https` bajo una autoridad `https` no hace que se rechace el documento: solo se ignora ese endpoint, con una advertencia que lo nombra, y el cierre de sesión no revoca entonces nada en el proveedor.

Un `ITokenClient` personalizado elige de qué lado cae un fallo: lance `BffTokenException(message, statusCode, error)`. El constructor que solo recibe el mensaje se interpreta como una concesión rechazada y termina la sesión. Un host de Node que llame él mismo a `RefreshCoordinator.ensureFresh` debe gestionar `BffRefreshUnavailableError`.

## Cuando se interrumpe una renovación {#when-a-refresh-is-interrupted}

Un token de actualización es rotatorio: canjearlo lo consume. Por eso, una vez que el BFF ha enviado uno, el resultado se lleva hasta el almacén de sesiones:

- La renovación no se detiene cuando se aborta la solicitud que la inició.
- Las solicitudes esperan 10 segundos a la llamada de token. Después reciben el token de acceso actual mientras siga siendo válido y, si no, un 503 con `Retry-After`, y la llamada continúa sin ellas: su respuesta se guarda como una que llega a tiempo, y la instancia no inicia entretanto un segundo canje para la sesión.
- La propia llamada de token se abandona a los 60 segundos, aunque el `HttpClient` permita más (un tiempo de espera más corto de `HttpClient` o `fetch` sigue aplicándose). Un `ITokenClient.RefreshAsync` personalizado debe respetar su token de cancelación: un resultado que llega después de los 60 segundos se descarta.
- Detener el proceso aún puede hacer que se pierda una renovación. Un host .NET que se detiene espera a las solicitudes que siguen esperando, pero no a una llamada de token cuyas solicitudes ya se han respondido todas. En Node, un proceso que sale pierde la llamada; `server.close()` sin `process.exit` deja que termine. En un host que suspende o detiene una función una vez enviada su respuesta (alojamiento serverless del adaptador de Next.js), una llamada de token que sobrevive a sus solicitudes puede no terminar o no guardarse. La siguiente renovación de una perdida presenta un token consumido.
- Una escritura de sesión fallida se reintenta. Si sigue fallando, los nuevos tokens se mantienen en memoria (como máximo 1000 sesiones, durante 10 minutos como máximo) y los escribe una solicitud posterior que llegue a la misma instancia. Otra instancia no puede verlos, y una instancia que se detiene los pierde; en ambos casos la siguiente renovación presenta un token consumido.
- Una sesión cerrada mediante `/bff/logout` en la misma instancia mientras se ejecutaba su renovación no se vuelve a escribir. Las demás eliminaciones se tratan más abajo.

`IBffSessionStore.SetAsync` crea además de reemplazar, así que el BFF lee la sesión justo antes de escribirla. Entre esas dos llamadas, una eliminación hecha por otra instancia aún puede sobrescribirse. Un bloqueo entre réplicas hace que eso sea menos probable para `/bff/logout`, pero no lo descarta: el cierre de sesión espera el bloqueo 5 segundos y después elimina la sesión de todos modos, así que una escritura de sesión en curso en ese momento puede hacer que la sesión reaparezca, y también una que se atasque durante más de 3 segundos y llegue después de que se haya liberado el bloqueo. El cierre de sesión por back-channel no toma el bloqueo, así que cualquier instancia puede sobrescribir su eliminación; los marcadores de eliminación del almacén por defecto de .NET cubren ese caso. Solo un almacén que rechace la escritura de una sesión eliminada descarta todo esto; uno que respete el token de cancelación (.NET) o cancele por sí mismo una escritura en un plazo de 3 segundos lo hace menos probable.

## Cierre de sesión {#logout}

`/bff/logout` revoca el token de actualización de la sesión (en la medida de lo posible), elimina la sesión, borra la cookie y redirige al endpoint de fin de sesión del host de autenticación con el `id_token_hint` de la sesión. Sin sesión no hay nada que finalizar en el host de autenticación, así que redirige directamente a `PostLogoutRedirectUri`. Con un `returnUrl`, el host de autenticación redirige de vuelta a `/bff/logout-callback`, que vuelve a validar el destino frente a `ReturnUrlAllowlist` y redirige allí. Registre ese callback como URI de redirección posterior al cierre de sesión del cliente. Una revocación que el host de autenticación responde con un 5xx o un 429, o no responde, se intenta una vez más; si también falla, se registra una advertencia sin el token. El segundo intento llega 500 ms después del primero, o después del `Retry-After` de un 429 o un 503 cuando este es más largo; cuando `Retry-After` pide más de lo que queda de los 2 segundos de más abajo, no hay segundo intento y la advertencia se registra enseguida. Cualquier otro rechazo (un 400 o un 401, por ejemplo por un secreto de cliente equivocado) no se vuelve a enviar: se registra una advertencia con el código de estado y el token no se revoca. El cierre de sesión espera como máximo 2 segundos por la revocación, por lo que un segundo intento aún pendiente continúa después de la respuesta.

El cierre de sesión por back-channel elimina sesiones en el servidor: por `sid` cuando el token de cierre de sesión lo incluye y, si no, todas las sesiones del `sub`. Las eliminaciones se limitan al inquilino cuyo emisor firmó el token, porque `sub` solo es único dentro de un emisor. El token de cierre de sesión debe llevar `iat` y ser reciente.

## Referencia de opciones (.NET) {#options-reference-net}

| Opción | Valor por defecto | Notas |
|---|---|---|
| `Authority`, `ClientId`, `ClientSecret` | obligatorio | No es obligatorio cuando se establece `TenantQueryParam`. |
| `Scope` | `openid profile offline_access` | `offline_access` habilita la renovación. |
| `BasePath` | `/bff` | |
| `CallbackPath` | `/bff/callback` | Debe coincidir con el URI de redirección registrado. |
| `CookieName` | `__Host-agbff` | El prefijo `__Host-` impone Secure, `Path=/` y ningún Domain, por lo que requiere https. Sustitúyalo para el desarrollo local con http. |
| `SessionLifetime` | 8 horas | Tope absoluto con independencia de las renovaciones. |
| `PersistentCookie` | `false` | Si es true, la cookie recibe un `Max-Age` acotado a `SessionLifetime` y sobrevive a un reinicio del navegador («mantener la sesión iniciada»). El cierre de sesión por back-channel sigue finalizando la sesión. |
| `CorrelationLifetime` | 30 minutos | Cuánto puede durar un inicio de sesión entre `/bff/login` y el callback. Cubre el registro, el correo de verificación y el inicio de sesión. |
| `RefreshThresholdSeconds` | 60 | |
| `ReturnUrlAllowlist` | vacío | Orígenes a los que puede apuntar un `returnUrl` no relativo. Las rutas relativas siempre se permiten; cualquier otra cosa se convierte en `/`. |
| `LoginPassthroughParams` | vacío | Nombres de parámetros de consulta que se copian de `/bff/login` a `/connect/authorize` (por ejemplo `idp_hint`). Los parámetros estándar siempre prevalecen. |
| `AntiForgeryHeader` | `X-Authagonal-Bff` | |
| `PostLogoutRedirectUri` | ninguno | |
| `WsTicketsEnabled`, `WsTicketLifetime`, `TicketExchangeParams` | desactivado, 30 s, vacío | Consulte [Autenticación de WebSocket](websocket-auth). |
| `TokenEndpointEnabled`, `TokenEndpointResources`, `TokenEndpointExchangeParams` | desactivado, vacío, vacío | Habilitarlo sin recursos falla al arrancar. |
| `Upstreams`, `ExchangeRoutes`, `AllowAnonymousProxyRequests` | vacío, vacío, `false` | Consulte [El proxy](#the-proxy). |
| `TenantQueryParam` | ninguno | Modo multiinquilino, más abajo. |

`SessionMode` solo tiene implementado `Store`; `Stateless` está reservado y falla al arrancar.

El paquete de Node acepta los equivalentes en camelCase de `authority`, `clientId`, `clientSecret`, `scope`, `basePath`, `callbackPath`, `cookieName`, `refreshThresholdSeconds`, `returnUrlAllowlist`, `postLogoutRedirectUri`, `antiForgeryHeader`, `sessionLifetimeSeconds`, `upstreams` y `tenantQueryParam`, además de `cookieSecret`, `sessionStore`, `cookieProtector`, `tenantResolver` y `clientIp`. No incluye los endpoints de tickets de WebSocket ni de token.

## Sesiones y ejecución de más de una instancia {#sessions-and-running-more-than-one-instance}

Las sesiones se almacenan mediante `IBffSessionStore`. El valor por defecto es `IDistributedCache`, en memoria a menos que registre una caché real (Redis, por ejemplo) **antes** de `AddAuthagonalBff`.

Una caché compartida no basta por sí sola. La renovación de vuelo único es por proceso, mientras que la sesión y su token de actualización rotatorio residen en la caché compartida. Dos réplicas pueden leer la misma sesión, ver ambas que necesita renovarse y canjear ambas el mismo token de actualización. El host de autenticación interpreta el segundo canje como la reutilización de un token robado y revoca toda la familia de concesiones, lo que cierra la sesión del usuario en todas partes. Proporcione un bloqueo entre réplicas de una de estas dos maneras:

- **Registre un `ILeaseProvider`** (cualquier backend). Los proveedores de Azure, AWS y SQL incluyen uno mediante `AddAuthagonalClustering`. Consulte [Escalado](scaling).
- **Implemente `IBffRefreshLockStore` en su almacén de sesiones** (`TryAcquireRefreshLockAsync(sessionId, ttl)` y `ReleaseRefreshLockAsync`). Es una escritura condicional con TTL, por ejemplo `SET NX PX` en Redis. El almacén por defecto no puede ofrecerlo porque `IDistributedCache` no tiene una operación de escritura solo si no existe. El almacén de sesiones de Node incluye los equivalentes `acquireRefreshLock` / `releaseRefreshLock`.

El bloqueo se mantiene durante toda la renovación. Un lease de `ILeaseProvider` se toma por 30 segundos y se renueva cada 10. `IBffRefreshLockStore` y el bloqueo de Node no se pueden ampliar, así que se solicitan por 90 segundos (30 para un cierre de sesión). Un bloqueo que queda abandonado, porque una instancia muere mientras lo tiene o porque falla su liberación, retrasa la siguiente renovación de esa sesión hasta 30 segundos con un lease y 90 con los otros dos, tanto en una instancia cuya liberación falló como en las demás; entretanto las solicitudes reciben el token de acceso actual, o un 503 una vez que ha caducado. Una instancia que tiene nuevos tokens que no pudo escribir sigue sirviéndolos mientras dure su token de acceso, sin esperar el bloqueo. Un bloqueo concedido a una solicitud que ya se había dado por abandonada se libera cuando llega la respuesta.

Sin ninguno de los dos, el despliegue depende de `Auth:RefreshTokenReuseGraceSeconds` del host de autenticación, cuyo valor por defecto en el host Server es 0 (estricto). El BFF registra una advertencia al arrancar cuando el almacén de sesiones parece compartido y no hay ningún bloqueo.

Un lease de `ILeaseProvider` se nombra con el inquilino y el SHA-256 del identificador de sesión (`bff-refresh:<tenant>:<sha256>`); las versiones anteriores usaban el propio identificador de sesión. Durante una actualización gradual, las instancias antiguas y las nuevas toman, por tanto, leases distintos y no se excluyen entre sí. Si una de cada tipo renueva la misma sesión a la vez, ambas canjean el mismo token de actualización. Con `Auth:RefreshTokenReuseGraceSeconds` en 0 (el valor predeterminado del host Server), el host de autenticación interpreta el segundo canje como una reutilización: revoca los tokens que emitió a ese cliente para ese usuario, y el BFF cierra la sesión. Con una ventana de gracia configurada, la segunda petición recibe los tokens emitidos a la primera. Configure una mientras dure la actualización, o detenga las instancias antiguas antes de arrancar las nuevas. `IBffRefreshLockStore` y el bloqueo de Node no cambian. Cuando ya no quede ninguna instancia antigua, los leases con los nombres antiguos pueden borrarse; esos nombres contienen identificadores de sesión.

Un `IBffSessionStore` personalizado debe respetar el argumento `tenantKey` en `RemoveBySidAsync` y `RemoveBySubjectAsync`. Los demás puntos de extensión son `ICookieProtector` (por defecto: ASP.NET Data Protection) y `ITokenClient`.

## Muchos inquilinos desde un solo BFF {#many-tenants-from-one-bff}

Establezca `TenantQueryParam` (por ejemplo `"slug"`) y registre un `IBffTenantResolver`. `/bff/login?slug=acme` resuelve el `BffTenantConfig` del inquilino (autoridad, id de cliente, secreto, ámbito), la clave se guarda en la sesión para que las solicitudes posteriores la vuelvan a resolver, y el cierre de sesión por back-channel resuelve el inquilino a partir del `iss` del token mediante `ResolveByIssuerAsync`. Si `TenantQueryParam` no está establecido, el BFF es de un solo inquilino y se usan las opciones estáticas.

## Tokens intercambiados para otro origen {#exchanged-tokens-for-another-origin}

El modelo de cookies no puede llegar a un servidor de recursos en otro origen (por ejemplo, una aplicación en iframe que la SPA incrusta). `TokenEndpointEnabled` añade `GET /bff/token?resource=<audience>`, que devuelve `{ accessToken, expiresInSeconds }` para un token **intercambiado** según RFC 8693: dirigido a un recurso de `TokenEndpointResources` (cualquier otro produce un 400 `resource_not_allowed`), ligado a los valores de `TokenEndpointExchangeParams` presentes en la consulta y de vida corta. El navegador nunca recibe el token principal de la sesión y debe guardar el intercambiado solo en memoria. El cliente del inquilino necesita la concesión de intercambio de tokens y debe declarar los recursos como sus audiencias. Un intercambio denegado produce un 403.

### Fallos del intercambio {#exchange-failures}

Esto se aplica a las `ExchangeRoutes` del proxy, a `/bff/ws-ticket` y a `/bff/token`. Un 5xx, 408 o 429 del endpoint de token, un fallo de red, un tiempo de espera agotado o un cuerpo 2xx que no se puede leer se responde con 503 con `Retry-After`, y la sesión se conserva. Cualquier otra respuesta (cualquier otro 4xx, sea cual sea su `error`, y el `BffTokenException` que solo lleva mensaje de un `ITokenClient` personalizado) es un 403, registrado en el nivel Warning con el estado y el código de error. Ninguna de las dos se almacena en caché.

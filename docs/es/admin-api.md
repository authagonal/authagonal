---
layout: default
title: API de administración
locale: es
---

# API de administración

Los endpoints de administración requieren un token de acceso JWT con el ámbito `authagonal-admin` (configurable mediante `AdminApi:Scope`).

Todos los endpoints están bajo `/api/v1/`.

## Obtener el primer token de administración {#bootstrapping-the-first-admin-token}

Todos los endpoints `/api/v1/*` exigen un token de portador que lleve el ámbito de administración, pero la propia API de administración (y el [registro dinámico de clientes](client-registration)) **se niega a crear o actualizar cualquier cliente que tenga ese ámbito** (`403 forbidden_scope`), de modo que un cliente creado en tiempo de ejecución nunca puede escalar a administrador. La única forma de emitir un token de administración es un **cliente cargado desde la configuración**: `ClientSeedService` inserta o actualiza al iniciar las entradas de la sección de configuración `Clients:`, y la configuración es de confianza; la protección de ámbito prohibido solo se aplica a las API de tiempo de ejecución.

Cargue desde la configuración un cliente `client_credentials` con el ámbito de administración en `appsettings.json` (o en las variables de entorno / el almacén de secretos equivalentes):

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

(`ClientSecret` se convierte en hash al iniciar; proporcione `SecretHashes` en su lugar si prefiere guardar en la configuración solo un valor ya convertido en hash. `ClientId`/`ClientName`/`AllowedGrantTypes`/`AllowedScopes` se aceptan como alias de `Id`/`Name`/`GrantTypes`/`Scopes`.)

Después, canjee las credenciales por un token en el endpoint de token estándar:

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

La concesión `client_credentials` valida el ámbito solicitado contra los `AllowedScopes` del cliente; como el cliente cargado desde la configuración tiene `authagonal-admin`, se emite el token. Úselo como `Authorization: Bearer {access_token}` en cada llamada de administración:

```bash
curl https://auth.example.com/api/v1/clients -H "Authorization: Bearer eyJhbGci..."
```

Guarde el secreto del cliente cargado desde la configuración en el almacén de secretos de su despliegue; rotarlo consiste en un cambio de configuración + un reinicio.

## Usuarios {#users}

### Obtener un usuario {#get-user}

```
GET /api/v1/profile/{userId}
```

Devuelve el perfil y lo que una consola de soporte necesita para diagnosticar un problema de inicio de sesión:
`emailConfirmed`, `isActive`, `lockoutEnd`, `accessFailedCount`, `roles`, los
`externalLogins` vinculados y `hasPassword` (solo si existe, nunca el hash). Este último marca la diferencia
entre "ha olvidado su contraseña" y "nunca ha tenido una, inicia sesión con SSO",
que son consejos opuestos.

Devuelve los detalles del usuario, incluidos los vínculos con inicios de sesión externos. `phone` va acompañado de `phoneNumberConfirmed`, que indica si el número de teléfono está confirmado (lo trae la [migración desde Duende](migration) a partir de la columna `PhoneNumberConfirmed` del origen; es `false` en todos los demás usuarios). No es un claim de token ni de userinfo: `phone_number_verified` no se emite.

### Existencia de un usuario {#user-exists}

```
GET /api/v1/profile/{userId}/exists
```

Devuelve `204` si el usuario existe y `404` en caso contrario (una comprobación de existencia barata, sin cuerpo).

### Registrar un usuario {#register-user}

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

Crea un usuario y envía un correo de verificación. Devuelve `409 user_exists` si el correo electrónico ya está en uso.

Campos opcionales exclusivos de administración: `userId` (id proporcionado por quien llama; `409 user_id_in_use` en caso de colisión), `emailConfirmed` (crea el usuario ya verificado, sin enviar el correo de verificación), `companyName`, `organizationId`, `phone`, `locale` y `customAttributes` (un mapa de cadenas que se persiste en el usuario y se reenvía a los destinos de aprovisionamiento).

`skipProvisioning: true` crea la identidad sin ejecutar el aprovisionamiento. Está pensado para una aplicación
propia que es ELLA MISMA un destino de aprovisionamiento y ya está a mitad de configurar a este usuario: llama
aquí para emitir la identidad, no para recibir una llamada de vuelta sobre un usuario que está en plena
creación. Sin esta opción, esa aplicación recibe su propio Try para un usuario a medio construir, que solo lleva los
atributos que sobrevivieron al viaje de ida y vuelta y, si se recupera, acaba aprovisionando al usuario dos veces.

### Actualizar un usuario {#update-user}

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

`userId` es obligatorio; todos los demás campos son opcionales y solo se actualizan los que se proporcionan. La respuesta incluye `phone` y `phoneNumberConfirmed` junto a los demás campos del perfil.

`isActive` desactiva o reactiva la cuenta. `emailConfirmed` (que también se acepta como `emailVerified`)
marca la dirección como confirmada sin enviar un correo de verificación, para cuando la posesión se ha
demostrado de otro modo. También abre una cuenta cuya [dirección cambió un directorio](scim#a-change-of-address),
conservando sus métodos de inicio de sesión, también cuando la cuenta ya figura como confirmada.
Una cuenta así solo se confirma con una
solicitud que nombre, en `email`, la dirección que se confirma: sin él, o con una dirección distinta de la de la cuenta, la
respuesta es `409 confirmed_email_required` y no se aplica nada de la solicitud. `email` no se lee para nada más y
nunca cambia la dirección.

Cambiar `organizationId`, o desactivar la cuenta, provoca:
- La rotación del SecurityStamp (invalida todas las sesiones de cookie en un plazo de 30 minutos)
- La revocación de todos los tokens de actualización

Un bloqueo que solo surte efecto en el siguiente inicio de sesión no es un bloqueo; por eso la desactivación revoca
en lugar de esperar a la caducidad.

### Buscar usuarios {#search-users}

```
GET /api/v1/profile/search?q=jane&maxResults=20
```

Búsqueda por prefijo sobre los índices de correo electrónico y de nombre. Devuelve `{ "users": [ ... ] }`. Cada usuario incluye `phone` y `phoneNumberConfirmed`, igual que los usuarios de [Obtener un usuario por correo electrónico](#get-user-by-email) y de [Listar usuarios](#list-users).

### Obtener un usuario por correo electrónico {#get-user-by-email}

```
GET /api/v1/profile/by-email?email=jane@example.com
```

Búsqueda exacta, distinta de la búsqueda general, que es por prefijo y puede devolver varias personas. Quien
traduce "esta dirección" a "esta cuenta" quiere una respuesta o ninguna. `404` si no existe ese usuario.

### Listar usuarios {#list-users}

```
GET /api/v1/profile?organizationId=&count=100&continuationToken=
```

Listado del directorio paginado por cursor; devuelva el `continuationToken` recibido para obtener la página siguiente, y
deténgase cuando sea null. Se usan cursores en lugar de desplazamientos porque el almacén pagina por token: un desplazamiento
volvería a recorrer desde el principio en cada página. Cada usuario de la página incluye `phone` y `phoneNumberConfirmed`.

### Qué usuarios existen {#which-users-exist}

```
POST /api/v1/profile/exists
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Devuelve el subconjunto que existe, además de `truncated: true` cuando la solicitud superó el límite de 500 ids, de modo que
se informa a quien llama de que su lote se recortó, en lugar de responderle sin aviso sobre 500 de 600. Sirve para
conciliar un conjunto de ids con el de otro sistema.

### Estado de MFA de muchos usuarios {#mfa-status-for-many-users}

```
POST /api/v1/profile/mfa-status
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Devuelve `{ "statuses": { "a": true, "b": false }, "truncated": false }`: `true` significa que el usuario tiene al menos una credencial de MFA; una configuración sin terminar no cuenta. Limitado a 500 ids; `truncated: true` indica que la solicitud se recortó. Sirve para las insignias de "usa MFA" en una vista de directorio.

### Establecer una contraseña {#set-a-password}

```
POST /api/v1/profile/{userId}/set-password
Content-Type: application/json

{ "password": "N3w!Password" }
```

La vía de soporte para alguien que ha perdido el acceso a una cuenta cuya dirección ya no le llega. Está sujeta
a la política de contraseñas. Revoca todos los tokens de actualización y rota el security stamp: un cambio de
contraseña que deja en marcha las sesiones antiguas no ha cambiado quién puede actuar como esa persona. No demuestra una
[dirección que cambió un directorio](scim#a-change-of-address): esa cuenta sigue cerrada hasta que se demuestre la dirección.

### Desbloquear un usuario {#unlock-a-user}

```
POST /api/v1/profile/{userId}/unlock
```

Elimina el bloqueo y su recuento de intentos fallidos, de modo que la persona puede volver a entrar ahora y no cuando
el bloqueo caduque.

Establecer contraseña, desbloquear y actualizar: un cambio que coincide con otra escritura en la cuenta se vuelve a aplicar sobre la cuenta tal como esté entonces, y responde `409` `concurrent_update` si la cuenta no deja de cambiar. Un cambio de organización o una desactivación que responda así ya ha revocado los tokens de actualización. Del mismo modo, un establecimiento de contraseña que responda así ya ha anulado los enlaces de restablecimiento de la cuenta: los anula antes de escribir, para que un enlace abierto entretanto no pueda sustituir la contraseña. Un campo enviado con el valor que tenía la cuenta cuando la solicitud la leyó queda como lo dejó la otra escritura, y un `emailConfirmed: true` enviado para una dirección desde la que la cuenta ya se ha trasladado no se aplica (cuando la trasladó un directorio, la respuesta es `409 confirmed_email_required`).

### Eliminar un usuario {#delete-user}

```
DELETE /api/v1/profile/{userId}
```

Elimina el usuario, revoca todas las concesiones y lo desaprovisiona de todas las aplicaciones descendentes (en la medida de lo posible).

### Confirmar el correo electrónico {#confirm-email}

```
POST /api/v1/profile/confirm-email?token={token}
```

Marca la dirección como confirmada, con el token de un correo de verificación. También abre una cuenta cuya [dirección cambió un directorio](scim#a-change-of-address), conservando sus métodos de inicio de sesión.

### Enviar el correo de verificación {#send-verification-email}

```
POST /api/v1/profile/{userId}/send-verification-email
```

Envía por correo el enlace que confirma la dirección; `400 already_confirmed` cuando ya está confirmada. El enlace va al endpoint público `/api/auth/confirm-email`, así que seguirlo no abre una cuenta cuya [dirección cambió un directorio](scim#a-change-of-address).

### Vincular una identidad externa {#link-external-identity}

```
POST /api/v1/profile/{userId}/identities
Content-Type: application/json

{
  "provider": "saml:acme-azure",
  "providerKey": "external-user-id",
  "displayName": "Acme Corp Azure AD"
}
```

### Desvincular una identidad externa {#unlink-external-identity}

```
DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
```

Codifique `provider` y `externalUserId` para URL: un valor que contenga `/` se envía con `%2F`, y uno que contenga los propios caracteres `%2F`, con `%252F`. Solo se quita un vínculo que nombre a este usuario; la respuesta es `204` tanto si había uno como si no.

### Listar las organizaciones de un usuario {#list-a-users-organizations}

```
GET /api/v1/profile/{userId}/organizations
```

Devuelve `{ "items": [ { "organizationId", "slug", "name", "status", "roles", "groupRoles" } ] }`: cada organización de la que el usuario tiene una pertenencia, sea cual sea su estado, excepto `removed`. `groupRoles`, los roles que dan los [grupos SCIM](scim#groups) del usuario, se omite cuando está vacío. Se omite una pertenencia cuya organización ya no existe.

### Invitar a un usuario {#invite-user}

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

Solo `email` es obligatorio. Crea la cuenta (sin confirmar, sin contraseña utilizable) y envía por correo un enlace de un solo uso, válido durante 7 días, a `/accept-invite`. Con `organizationId` (el id de la organización, no su slug) la invitación es a esa organización: se escribe una pertenencia `invited` con `organizationRoles`, que pasa a `active` cuando la persona invitada establece una contraseña. El correo se redacta en el primer `Accept-Language` de su solicitud que la biblioteca incluye, si no en `locale` y, si no, en inglés. Consulte [Organizaciones](organizations#inviting-people).

Devuelve `200` con `{ "userId": "...", "email": "ada@acme.com" }` (la dirección en minúsculas). Un fallo es `{ "error", "error_description" }`:

| Estado | `error` | Cuándo |
|---|---|---|
| 400 | `email_required` | falta `email` o está en blanco |
| 400 | `invalid_email` | `email` no es una dirección utilizable |
| 400 | `invalid_role` | un rol de la organización empieza por `tenant:` o `platform:` |
| 404 | `organization_not_found` | `organizationId` no designa ninguna organización |
| 409 | `user_already_exists` | la dirección ya tiene una cuenta |

### Reenviar la invitación {#resend-invite}

```
POST /api/v1/profile/{userId}/resend-invite
```

Genera un enlace nuevo y lo envía. Devuelve `200` con `{ "sent": true }`. `404 user_not_found` para un usuario desconocido, `400 already_accepted` una vez confirmada la dirección (use un restablecimiento de contraseña, cuyo correo solo se envía a una cuenta que tiene contraseña) y `502 invite_email_failed` cuando no se puede enviar el correo. Mientras un [cambio de dirección](scim#a-change-of-address) hecho por un directorio está sin demostrar, no hay `already_accepted`, esté confirmada o no: lo que la cuenta tenía se elimina y el enlace se envía a la nueva dirección. Cuando en esa dirección no se puede iniciar sesión con ninguna contraseña, porque su dominio está encaminado a una conexión de empresa o una [regla de inicio de sesión](organizations#sign-in-rules) excluye la contraseña, la respuesta es en su lugar `409 address_confirmation_required` y no se elimina nada: [confirme la dirección](scim#what-an-administrator-can-do) (`PUT /api/v1/profile` con `emailConfirmed: true` y esa dirección como `email`). Toda cuenta que todavía no esté confirmada recibe la misma respuesta cuando una regla de inicio de sesión del dominio de su dirección excluye la contraseña: no se elimina nada y no se envía ningún correo. Cuando un inicio de sesión de empresa ya haya creado una segunda cuenta para la misma persona, una las dos. Tome el `provider` y el `providerKey` que la segunda cuenta enumera en `externalLogins`, añádalos a la primera cuenta con [Vincular una identidad externa](#link-external-identity) y confirme la dirección de la primera cuenta si todavía está sin demostrar. El inicio de sesión de empresa abre entonces la primera cuenta, y la segunda cuenta se puede eliminar. Cuando la dirección nunca se confirmó y en la cuenta no consta ninguna aceptación para la dirección que tiene ahora, primero se eliminan su contraseña, los inicios de sesión externos, los segundos factores, las sesiones y los grants, salvo los enlaces de contraseña y de invitación ya enviados. Una cuenta de una versión anterior que siga sin confirmar no tiene ese registro, salvo que un inicio de sesión a través de una conexión de confianza lo haya hecho desde la actualización; hasta entonces, eso incluye a la que aceptó una invitación en v0.32.0 solo iniciando sesión a través de una conexión: el reenvío la empieza de cero y la persona vuelve a aceptar desde el correo. Véase [Organizaciones](organizations).

## Gestión de MFA {#mfa-management}

### Obtener el estado de MFA {#get-mfa-status}

```
GET /api/v1/profile/{userId}/mfa
```

Devuelve el estado de MFA y los métodos registrados de un usuario.

### Restablecer toda la MFA {#reset-all-mfa}

```
DELETE /api/v1/profile/{userId}/mfa
```

Elimina todas las credenciales de MFA y establece `MfaEnabled=false`. El usuario tendrá que volver a registrarlas si es necesario.

### Eliminar una credencial de MFA concreta {#remove-specific-mfa-credential}

```
DELETE /api/v1/profile/{userId}/mfa/{credentialId}
```

Elimina una credencial de MFA concreta (por ejemplo, un autenticador perdido). Si se elimina el último método principal, la MFA se desactiva.

## Proveedores de SSO {#sso-providers}

### Proveedores SAML {#saml-providers}

```
POST   /api/v1/saml/connections                    # Create
GET    /api/v1/saml/connections/{connectionId}     # Get one
PUT    /api/v1/saml/connections/{connectionId}     # Update (partial: only supplied fields change)
DELETE /api/v1/saml/connections/{connectionId}     # Delete
```

La creación requiere `connectionName`, `entityId` y **exactamente uno de** `metadataLocation` (una URL de metadatos) o `metadataXml` (metadatos del IdP pegados, para IdP sin URL de metadatos; se validan sintácticamente y se condensan al guardar). Opcionales: `nameIdFormat` (omítalo para el valor predeterminado emailAddress, `"none"` para omitir NameIDPolicy, recomendado para ADFS, o una URN de formato NameID), `signAuthnRequests`, `iconUrl`, `allowedDomains`, `disableJitProvisioning`, `organizationId`, `allowUnstatedAuthTime` (por defecto `false`, también se acepta al actualizar, consulte [un proveedor que no dice cuándo autenticó al usuario](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user)). Cada conexión recibe un par de claves de SP generado por el servidor, que la API nunca devuelve. Consulte [SAML](saml) para más detalles.

`organizationId` limita la conexión a una [organización](organizations): solo se ofrece cuando esa organización está seleccionada, sus `allowedDomains` solo se comparan dentro de ella (y *no* se escriben en el índice de dominios de SSO de todo el inquilino), y todo el que inicia sesión a través de ella se convierte en miembro de ella. Omitido o `null` = una conexión de nivel de inquilino. Una organización que no existe produce `400 unknown_organization`. En una actualización, `null` (campo ausente) deja el alcance como está, `""` devuelve la conexión al nivel de inquilino, y cualquiera de los dos sentidos reescribe el índice de dominios en consecuencia. Consulte [Conexiones limitadas a una organización](self-service-sso#organisation-scoped-connections).

### Proveedores OIDC {#oidc-providers}

```
POST   /api/v1/oidc/connections                    # Create
GET    /api/v1/oidc/connections/{connectionId}     # Get one
PUT    /api/v1/oidc/connections/{connectionId}     # Update allowUnstatedAuthTime
DELETE /api/v1/oidc/connections/{connectionId}     # Delete
```

La creación requiere `connectionName`, `metadataLocation`, `clientId`, `clientSecret`, `redirectUrl`. Opcionales: `iconUrl`, `allowedDomains`, `passthroughParams`, `organizationId` (con el mismo significado que en una conexión SAML, arriba), `allowUnstatedAuthTime` (por defecto `false`). El secreto del cliente está protegido en reposo y nunca se devuelve. La ruta de actualización solo admite `allowUnstatedAuthTime`: un campo que no conoce se ignora, como en la ruta de actualización SAML, y un campo omitido queda como está. Consulte [Federación OIDC](oidc-federation).

Una conexión SAML u OIDC **de nivel de inquilino** también acepta `registrationDomains`, una lista de dominios de correo: al registrarse, una dirección en uno de ellos (o en un subdominio) se dirige a esa conexión con `409 sso_required` y una `redirectUrl` que lleva la dirección como `loginHint`. Así, una política como `["acme.com", "acme.co.uk"]` pasa a ser configuración. Cada entrada se recorta, se pasa a minúsculas y se deduplica, y debe ser un dominio simple (`400 invalid_domain`). Se establece al crear, se reemplaza al actualizar cuando se indica (omitirla la deja como está) y se lee de vuelta como `registrationDomains`. La lista de una conexión OIDC queda fijada al crearla: su ruta de actualización solo acepta `allowUnstatedAuthTime`. Una conexión propia de la organización no puede llevarlos: `400 invalid_request`. A diferencia de `allowedDomains`, nunca rechaza un inicio de sesión con contraseña; véase [Dominios de registro](organizations#registration-domains).

### Dominios de SSO {#sso-domains}

```
GET    /api/v1/sso/domains                 # List all
```

## Clientes {#clients}

Gestione clientes OAuth en tiempo de ejecución. Todas las rutas requieren la política `IdentityAdmin` (el ámbito de administración).

```
GET    /api/v1/clients              # List all clients
GET    /api/v1/clients/{clientId}   # Get one client
POST   /api/v1/clients              # Create a client
PUT    /api/v1/clients/{clientId}   # Update a client
DELETE /api/v1/clients/{clientId}   # Delete a client
```

### Crear / actualizar un cliente {#create--update-client}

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

`POST` devuelve `409` si el cliente ya existe. `PUT` actualiza un cliente existente (`404` si no se encuentra); en una actualización, solo se comprueba la escalada de privilegios de los ámbitos recién añadidos.

Notas:

- **Los hashes de los secretos nunca se devuelven.** `clientSecretHashes` se elimina de todas las respuestas (listado, obtención, creación, actualización). En una actualización, omitir `clientSecretHashes` conserva el secreto almacenado; proporcionar hashes nuevos lo rota.
- **El ámbito de administración no se puede conceder a un cliente.** Solicitar `AdminApi:Scope` (por defecto `authagonal-admin`) en `allowedScopes` devuelve `403 forbidden_scope`; ningún cliente puede tener el ámbito de administración, porque de lo contrario un cliente `client_credentials` podría emitir tokens de administración indefinidamente.
- Añadir ámbitos que quien llama no tiene permiso para conceder devuelve `403`.
- **`brandingSet`** nombra el [conjunto de marca](#branding-sets) que visten las páginas de inicio de sesión del cliente. En `PUT`, omitirlo conserva el valor guardado, y `null` o `""` lo borra. Un nombre que no es de ningún conjunto se rechaza con `400 invalid_request`. Eso solo se comprueba cuando la solicitud envía el campo, así que un cliente cuyo conjunto se eliminó todavía se puede editar. Un `PUT` que devuelve el registro completo también envía el campo.

## Ámbitos {#scopes}

Gestione ámbitos de OAuth personalizados en tiempo de ejecución. Consulte [Ámbitos de OAuth](scopes) para ver el modelo de ámbitos completo.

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

Devuelve `201` al crear (`409` si el ámbito ya existe), el JSON del ámbito al obtener o actualizar, y `204` al eliminar.

## Conjuntos de marca {#branding-sets}

Gestione los [conjuntos de marca](branding#branding-sets) en tiempo de ejecución. Todas las rutas requieren la directiva `IdentityAdmin`. Un cambio se ve en la siguiente página de inicio de sesión servida.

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

Un conjunto se devuelve así:

```json
{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" },
  "createdAt": "2026-01-15T09:30:00+00:00",
  "updatedAt": "2026-01-15T09:30:00+00:00"
}
```

| Ruta | Éxito | Errores |
|---|---|---|
| `GET /` | `200` `{ "brandingSets": [ ... ] }` | |
| `GET /{name}` | `200`, el conjunto | `404` |
| `POST /` | `201`, el conjunto, con una cabecera `Location` | `400 invalid_request`, `409 branding_set_exists` |
| `PUT /{name}` | `200`, el conjunto | `404`, `400 invalid_request` |
| `DELETE /{name}` | `204` | `404` |

- `name` tiene de 1 a 64 letras ASCII, dígitos, `-`, `_` y `.`, empieza por una letra o un dígito y distingue mayúsculas de minúsculas.
- `branding` es un objeto JSON con la [forma de `branding.json`](branding#options). `PUT` recibe `{ "branding": { ... } }` y sustituye el documento entero.
- `branding` tiene como máximo 32 000 caracteres de JSON. Uno más largo da `400 invalid_request`, y `error_description` nombra el límite.
- `400 invalid_request` es para un nombre no válido, un `branding` que no es un objeto, o una clave conocida con un valor del tipo equivocado, en cuyo caso `error_description` nombra la clave. Las demás claves se guardan y no tienen efecto.
- Un conjunto se puede eliminar mientras haya clientes que lo nombren. Sus páginas vuelven a la personalización de marca del inquilino.
- Un host que no registra ningún `IBrandingSetStore` responde `501 not_supported` en las cinco rutas, y rechaza el `brandingSet` de un cliente con `400 invalid_request`.

## Aplicaciones de aprovisionamiento {#provisioning-apps}

Gestione en tiempo de ejecución las aplicaciones descendentes que reciben el aprovisionamiento. Todas las rutas requieren la política `IdentityAdmin`.

```
GET    /api/v1/provisioning/apps               # List apps (also returns the configured limit)
POST   /api/v1/provisioning/apps               # Create an app
PUT    /api/v1/provisioning/apps/{appId}       # Update an app
DELETE /api/v1/provisioning/apps/{appId}       # Delete an app
POST   /api/v1/provisioning/apps/{appId}/test  # Send a test /try call to the app's callback
```

### Crear / actualizar una aplicación de aprovisionamiento {#create--update-provisioning-app}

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

- `name` y `callbackUrl` son obligatorios; `callbackUrl` debe ser una URL `http(s)` absoluta.
- `tryTimeoutSeconds` se limita al rango 5–300.
- `receiveGroups` envía a la aplicación [callbacks de grupos](provisioning#group-callbacks). `false` por defecto; una actualización que lo omita no lo cambia. Cada aplicación listada lo muestra.
- **La clave de API nunca se devuelve.** Las respuestas exponen `hasApiKey` (un booleano) en lugar de la propia clave. En una actualización, omitir `apiKey` la deja sin cambios, una cadena vacía la borra y un valor la sustituye.
- La creación está sujeta a una cuota configurable por despliegue (`IProvisioningAppQuota`); superarla devuelve `400 provisioning_app_limit`. La respuesta del listado incluye el `limit` actual.

### Probar una aplicación de aprovisionamiento {#test-a-provisioning-app}

```
POST /api/v1/provisioning/apps/{appId}/test
```

Envía un `POST {callbackUrl}/try` sintético con una carga de ejemplo (y la clave de API de la aplicación como token de portador, si está establecida) y devuelve `{ success, statusCode, body }` para que pueda verificar la conectividad desde la interfaz de administración.

## Roles {#roles}

### Listar roles {#list-roles}

```
GET /api/v1/roles
```

### Obtener un rol {#get-role}

```
GET /api/v1/roles/{roleId}
```

### Crear un rol {#create-role}

```
POST /api/v1/roles
Content-Type: application/json

{
  "name": "admin",
  "description": "Administrator role"
}
```

### Actualizar un rol {#update-role}

```
PUT /api/v1/roles/{roleId}
Content-Type: application/json

{
  "name": "admin",
  "description": "Updated description"
}
```

### Eliminar un rol {#delete-role}

```
DELETE /api/v1/roles/{roleId}
```

### Asignar un rol a un usuario {#assign-role-to-user}

```
POST /api/v1/roles/assign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

La asignación se hace por **nombre de rol**, no por id de rol. Devuelve la lista de roles actualizada del usuario.

### Quitar un rol a un usuario {#unassign-role-from-user}

```
POST /api/v1/roles/unassign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

### Obtener los roles de un usuario {#get-users-roles}

```
GET /api/v1/roles/user/{userId}
```

### Usuarios de un rol {#users-in-a-role}

```
GET /api/v1/roles/{roleName}/users?maxResults=200
```

La operación inversa de la anterior (quién tiene este rol), que se responde a partir de un índice de pertenencia a roles en lugar
de leer todos los usuarios. Devuelve `{ "roleName": "...", "members": [ { "userId", "email", "firstName",
"lastName", "roles" } ] }`; cada miembro lleva su conjunto completo de roles, porque una consola que lista un
rol casi siempre quiere mostrar qué otros roles tienen sus miembros.

`404 role_not_found` para un rol que no existe, en lugar de una lista vacía: "nadie tiene este rol"
y "ha escrito mal el rol" son problemas distintos. `501 not_supported` si el almacén configurado
no indexa la pertenencia a roles, por el mismo motivo: una lista de miembros vacía se leería como
"nadie administra esto".

Las cuentas escritas antes de que existiera el índice son invisibles para él hasta que se reindexan
(`IUserStore.ReindexUserAsync`, que inserta o actualiza las pertenencias de un usuario sin eliminar ninguna).

## Organizaciones {#organizations}

Las organizaciones, sus miembros y sus dominios de correo (consulte [Organizaciones](organizations) para saber qué significan). Los fallos son `{ "error": "<code>", "error_description": "..." }` con estado `400` (entrada no válida), `404` (no encontrado) o `409` (conflicto).

Las listas se paginan con `?cursor={cursor}&limit={limit}`: `limit` se limita a 1..200 (50 por defecto) y la respuesta es `{ "items": [...], "nextCursor": "..." }`, con `nextCursor` nulo en la última página. Devuelva `nextCursor` sin modificar; un cursor que la lista no emitió es `400 invalid_cursor`.

Una organización es `{ "id", "slug", "name", "brandingJson", "metadata", "enabled", "requireMembershipForTokens", "allowAutoMembership", "createdAt", "updatedAt", "domains", "signInRules" }`. `signInRules` es la [regla de inicio de sesión](#sign-in-rules) de la organización, `null` cuando no hay ninguna; solo cambia con estas rutas, nunca con una actualización. `domainsCheckedAt`, cuándo la [nueva comprobación](organizations#re-checking-a-verified-domain) consultó por última vez juntos los dominios sanos que no tienen fecha propia, se omite hasta que la comprobación lo pone; una actualización no puede cambiarlo. Un dominio cuya comprobación no se completó en la ejecución que lo puso tiene un `lastConfirmedAt` propio cuando la fila de la organización tenía sitio para él. `scim`, la [configuración de SCIM](#scim-settings) de la organización, se omite cuando no hay ninguna, y también cambia solo con sus propias rutas.

### Listar organizaciones {#list-organizations}

```
GET /api/v1/organizations?cursor={cursor}&limit={limit}
```

`200`, ordenadas por id. `400 invalid_cursor`.

### Crear una organización {#create-organization}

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

`slug` y `name` son obligatorios; el resto es opcional y conserva el valor predeterminado de la organización si se omite. `brandingJson` es una cadena que contiene un objeto JSON. Devuelve `201` con una cabecera `Location` y la organización; su `id` es `org_` seguido de 32 dígitos hexadecimales.

| Estado | `error` | Cuándo |
|---|---|---|
| 400 | `slug_required` | falta `slug` o está en blanco |
| 400 | `slug_invalid` | `slug` no son de 1 a 64 letras minúsculas, dígitos y guiones interiores |
| 400 | `name_required` | falta `name` o está en blanco |
| 400 | `invalid_branding_json` | `brandingJson` no es un objeto JSON |
| 400 | `organization_too_large` | la organización, con su marca y sus metadatos, es mayor de lo que admite el proveedor de almacenamiento; no se crea nada |
| 409 | `slug_taken` | otra organización tiene el valor como slug o como id, incluida una creación concurrente |

### Obtener una organización {#get-organization}

```
GET /api/v1/organizations/{idOrSlug}
```

`200`, buscada primero por id y luego por slug. `404 organization_not_found`.

### Actualizar una organización {#update-organization}

```
PUT /api/v1/organizations/{id}
Content-Type: application/json

{ "name": "Acme Corporation", "enabled": true }
```

Todos los campos son opcionales y cambian solo a sí mismos: `name`, `brandingJson`, `enabled`, `requireMembershipForTokens`, `allowAutoMembership` y `metadata` (se sustituye por completo; `{}` elimina todas las claves salvo `legacyOrganizationId`, que escribe el backfill y sobrevive a cualquier sustitución). `slug` se acepta solo para rechazarlo cuando difiere. Devuelve `200` con la organización. `404 organization_not_found`, `400 slug_immutable`, `400 invalid_branding_json`, `400 organization_too_large` (la organización queda como estaba).

### Eliminar una organización {#delete-organization}

```
DELETE /api/v1/organizations/{id}
```

Elimina todas las pertenencias y luego la organización. Eliminar una organización también elimina sus grupos SCIM `organization:{orgId}` y revoca sus tokens SCIM con alcance de organización. `204`; `404 organization_not_found`.

### Listar miembros {#list-members}

```
GET /api/v1/organizations/{id}/members?cursor={cursor}&limit={limit}
```

Una página, ordenada por id de usuario, de `{ "organizationId", "userId", "email", "name", "status", "roles", "groupRoles", "scim", "createdAt", "updatedAt" }`; `email` y `name` proceden del registro del usuario y son nulos cuando ya no existe. `roles` son los roles que establece esta API. `groupRoles` son los que dan los [grupos SCIM](scim#groups) del miembro; se omite cuando está vacío. `scim` es `{ "userName", "refusedUserName", "externalId", "createdAccount", "roleNames", "turnedOff" }`, cómo llama el [directorio](scim#members) de la organización al miembro; se omite cuando SCIM nunca ha vinculado la pertenencia. Dentro de él, `userName`, `refusedUserName`, `externalId` y `roleNames` se omiten cuando no están establecidos, y `turnedOff` cuando es false. `turnedOff` es true cuando el directorio envió `active: false` para alguien que nunca fue miembro y a quien no habría podido incorporar. `404 organization_not_found`, `400 invalid_cursor`. Una pertenencia [`removed`](organizations#granting-membership) no se lista y no se puede actualizar (`404 membership_not_found`). Añadir a la persona la sustituye, y [quitarla](#remove-member) borra el `organizationId` de la cuenta cuando nombra a esta organización.

### Añadir un miembro {#add-member}

```
POST /api/v1/organizations/{id}/members
Content-Type: application/json

{ "userId": "user-id", "status": "active", "roles": ["Auditor"] }
```

Designa a un usuario existente por `userId` (se comprueba primero) o por `email`. `status` es `invited`, `active` (el valor predeterminado) o `suspended`; `roles` es opcional. Devuelve `201` con una cabecera `Location` y la pertenencia. Un rol es cualquier nombre que use el host, como `Member`, `Administrator` o `AccountOwner`; llega al claim `roles` del miembro y supera el control de un ámbito restringido por rol en `/connect/authorize` (véase [Ámbitos restringidos por rol en la autorización](organizations#role-gated-scopes-at-authorize)).

| Estado | `error` | Cuándo |
|---|---|---|
| 404 | `organization_not_found` | no existe esa organización |
| 404 | `user_not_found` | ni `userId` ni `email` designan a un usuario |
| 409 | `membership_exists` | el usuario ya es miembro |
| 409 | `membership_changed` | la pertenencia cambió o se quitó mientras se escribía, y no hay ninguna; vuelva a enviarla |
| 400 | `invalid_role` | un rol empieza por `tenant:` o `platform:` |
| 400 | `invalid_status` | `status` no es ninguno de los tres |

### Actualizar un miembro {#update-member}

```
PUT /api/v1/organizations/{id}/members/{userId}
Content-Type: application/json

{ "status": "suspended", "roles": [] }
```

Ambos campos son opcionales. Devuelve `200` con la pertenencia. `404 membership_not_found`, `400 invalid_status`, `400 invalid_role`. Un cambio solo de los roles dispara `organization.member.roles_changed`, y un cambio de estado dispara `organization.member.invited`, `organization.member.joined` u `organization.member.suspended`, cuando los eventos están activados. `409 membership_changed` (la pertenencia no dejó de cambiar mientras se escribía esta actualización; vuelva a enviarla).

### Quitar un miembro {#remove-member}

```
DELETE /api/v1/organizations/{id}/members/{userId}
```

`204`; `404 membership_not_found`. El usuario también se quita de los grupos SCIM de la organización; no se envía ningún [callback de grupos](provisioning#group-callbacks).

### Añadir un dominio {#add-domain}

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com" }
```

Reclama el dominio, sin verificar. El dominio se pasa antes a minúsculas y se recortan los espacios, y debe ser un nombre simple como `acme.com`. Devuelve `201` con una cabecera `Location` y `{ "domain", "verified", "verifiedAt", "createdAt", "lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt", "recordName", "recordValue" }`; publique un registro TXT en `recordName` con el valor `recordValue` (consulte [Verificación de dominios](organizations#domain-verification)).

Para registrar el dominio como verificado de inmediato y sin prueba de DNS (un host que tiene su propia prueba o que importa dominios verificados desde otro sistema), añada `"verified": true`:

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com", "verified": true }
```

`VerifiedAt` se establece al momento, tanto en una reclamación nueva como en una sin verificar que ya existía, que de otro modo daría `409 domain_exists`; un dominio ya verificado se devuelve sin cambios. La respuesta tiene la misma forma `201`, con `verified: true`. El dominio de otra organización sigue dando `409 domain_taken`, y sin la marca una reclamación sigue sin verificar. La fila de auditoría es `organization.domain_added` (reclamación nueva) o `organization.domain_verified` (reclamación existente); su detalle termina en `proof=none`. Una reclamación registrada así no conserva token de verificación, por lo que su `recordValue` es una cadena vacía: no hay ningún registro que publicar.

| Estado | `error` | Cuándo |
|---|---|---|
| 404 | `organization_not_found` | no existe esa organización |
| 400 | `domain_invalid` | no es un nombre de dominio simple |
| 409 | `domain_exists` | esta organización ya lo reclama |
| 409 | `domain_taken` | otra organización lo reclama, verificado o no |
| 400 | `organization_too_large` | la organización con este dominio es mayor de lo que admite el proveedor de almacenamiento |

### Verificar un dominio {#verify-domain}

```
POST /api/v1/organizations/{id}/domains/{domain}/verify
```

Consulta el registro TXT. Devuelve `200` con el dominio (`verified: true`), también cuando ya estaba verificado; un dominio caducado se consulta de nuevo y se anula la caducidad. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`, `409 domain_taken` y `409 verification_failed` cuando el registro falta o es incorrecto; su `error_description` da el nombre y el valor que hay que publicar y lo que se encontró. También responde `409 verification_failed` cuando el token de la reclamación ya no es el que se consultó, como cuando el dominio se ha eliminado y vuelto a añadir entretanto; una organización desactivada o eliminada, o un dominio eliminado, mientras `verify` estaba en curso, se quedan así.

### Quitar un dominio {#remove-domain}

```
DELETE /api/v1/organizations/{id}/domains/{domain}
```

`204`. Los miembros no se tocan. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`.

### Listar eventos de organización {#list-organization-events}

```
GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}
```

Los [eventos de organización](organizations#organization-events) registrados de la organización, como una página de eventos, **del más reciente al más antiguo**: el orden inverso al de su confirmación en el almacén de eventos y su entrega, sin ordenar nunca por `occurredAt` ni por `version`. Paginados como [Listar miembros](#list-members) (`limit` se limita a 1..200, 50 por defecto; la respuesta es `{ "items": [...], "nextCursor": "..." }`, con `nextCursor` null en la última página) y con la misma autorización de administración. Un elemento es `{ "id", "type", "organizationId", "version", "occurredAt", "organization", "membership", "domain" }`, donde `type` es uno de los diez tipos de evento (`organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified`, `organization.domain.removed`) y `organization`, `membership` y `domain` están establecidos según indica el tipo. Los eventos entregados se conservan durante `OrganizationEventOptions.Retention` (30 días por defecto); los no entregados, hasta que se entreguen. Una organización eliminada sigue devolviendo sus eventos registrados, con su evento `organization.deleted` primero (los más recientes primero), hasta que se depuran (un evento entregado se va `Retention` después de su `occurredAt`); `organization_not_found` solo se devuelve para un id sin organización, sin cursor y sin eventos. `organization`, `membership` y `domain` son `null` donde el tipo no establece ninguno, y son los modelos almacenados, en camelCase, tal como los recibe el sumidero del host, no los cuerpos de respuesta de la API de administración: la `organization` de un evento lleva `displayName` donde `GET /organizations/{id}` lleva `name`, y una `domain` es `{ "domain", "verificationToken", "createdAt", "verifiedAt" }` donde la de la API de administración es `{ "domain", "verified", "verifiedAt", "createdAt", "recordName", "recordValue" }`.

| Estado | `error` | Cuándo |
|---|---|---|
| 404 | `organization_not_found` | no existe tal organización, la petición no lleva cursor y no hay eventos registrados para el id |
| 404 | `organization_events_not_enabled` | los eventos de organización no están activados: el host no ha llamado a `AddAuthagonalOrganizationEvents` |
| 400 | `invalid_cursor` | un cursor que el listado no emitió |

### Reglas de inicio de sesión {#sign-in-rules}

```
GET    /api/v1/organizations/{id}/sign-in-rules    # Show
PUT    /api/v1/organizations/{id}/sign-in-rules    # Set (replaces the whole rule)
DELETE /api/v1/organizations/{id}/sign-in-rules    # Clear
```

Qué métodos pueden usar los miembros de una organización, y desde qué inquilinos de Entra y dominios alojados; lo que hace una regla está en [Reglas de inicio de sesión](organizations#sign-in-rules). El cuerpo de `PUT` y la respuesta de `GET` y `PUT`:

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

`methods` enumera `password`, `passkey` e ids de conexión (de nivel de inquilino o propias de la organización); `tenantPins` asocia un id de conexión de `methods` a sus ids de inquilino de Entra; `hostedDomainPins` enumera ids de conexión de `methods`. Ambos pins son opcionales y por defecto están vacíos. `PUT` recorta cada valor, quita repeticiones y responde `200` con la regla guardada. `GET` responde `404 sign_in_rules_not_found` mientras la organización no tenga ninguna (el `GET` de la propia organización muestra `signInRules` como `null`), y `DELETE` responde `204` y es idempotente. Cada escritura se audita como `organization.sign_in_rules_set` u `organization.sign_in_rules_cleared` y se aplica al instante en la instancia que la atendió.

| Estado | `error` | Cuándo |
|---|---|---|
| 404 | `organization_not_found` | no existe esa organización |
| 400 | `invalid_sign_in_rules` | `PUT` sin cuerpo |
| 400 | `methods_required` | `methods` está vacío |
| 400 | `unknown_method` | un método no es `password`, `passkey` ni una conexión que esta organización pueda usar |
| 400 | `invalid_pin` | un pin nombra una conexión que no está en `methods` o que no es OIDC |
| 400 | `sign_in_rules_too_large` | la regla ocupa más de 30.000 caracteres de JSON |
| 400 | `invalid_tenant_id` | un id de inquilino está vacío, o una conexión de `tenantPins` no enumera ninguno |

### Configuración de SCIM {#scim-settings}

```
GET    /api/v1/organizations/{id}/scim    # Show
PUT    /api/v1/organizations/{id}/scim    # Set (replaces all the settings)
DELETE /api/v1/organizations/{id}/scim    # Clear
```

Lo que necesita el [directorio SCIM](scim#organization-scoped-scim) de una organización: sus inquilinos en los [emisores externos](scim#external-issuers) y sus nombres de rol. El cuerpo de `PUT` y la respuesta de `GET` y `PUT`:

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Todos los campos son opcionales, y el que no se establece se omite en la respuesta. `issuer` es el `Name` de un emisor configurado. `DELETE` responde `204` y es idempotente. Un cambio se aplica a la siguiente solicitud SCIM en todas las instancias, y `PUT` y `DELETE` vuelven a calcular los roles de grupo de los miembros. Las escrituras se registran en la auditoría como `organization.scim_settings_set` y `organization.scim_settings_cleared`.

| Status | `error` | Cuándo |
|---|---|---|
| 404 | `organization_not_found` | no existe esa organización |
| 404 | `scim_settings_not_found` | `GET`, y la organización no tiene configuración |
| 400 | `invalid_scim_settings` | `PUT` no tiene cuerpo, o hay un nombre vacío en `roleMap` o `groupRoles` |
| 400 | `unknown_issuer` | `issuer` no es un emisor configurado |
| 400 | `invalid_tenant_id` | un `tenantId` está vacío |
| 400 | `invalid_role` | un rol está vacío |
| 400 | `role_reserved` | un rol empieza por `tenant:` o `platform:` |
| 400 | `scim_settings_too_large` | la configuración ocupa más de 30 000 caracteres de JSON |
| 409 | `scim_tenant_taken` | otra organización tiene el inquilino de ese emisor (comparado sin distinguir mayúsculas de minúsculas) |

### Crear organizaciones con backfill {#backfill-organizations}

```
POST /api/v1/organizations/backfill
Content-Type: application/json

{ "dryRun": true }
```

Crea organizaciones y pertenencias a partir del `OrganizationId` heredado de los usuarios. `dryRun` es true por defecto, con o sin cuerpo, y entonces no se escribe nada. Devuelve `200` con `{ "dryRun", "organizationsCreated", "membershipsCreated", "usersSkipped", "organizations": [ { "legacyValue", "slug", "users" } ], "truncated" }`. Consulte [Backfill](organizations#backfill).

## Tokens de SCIM {#scim-tokens}

### Generar un token {#generate-token}

```
POST /api/v1/scim/tokens
Content-Type: application/json

{
  "clientId": "client-id",
  "description": "Entra provisioning",
  "expiresInDays": 365
}
```

`description` y `expiresInDays` son opcionales (omita `expiresInDays` para un token que no caduca). Devuelve el token en bruto una sola vez. Guárdelo de forma segura: no se puede volver a recuperar.

`organizationId` es opcional y etiqueta a cada usuario que crea el token (consulte [Organizaciones](organizations#membership-from-a-scim-token)). Debe designar una organización existente: si no, el resultado es `400 unknown_organization`, y un valor mal formado da `400 invalid_request`.

`"organizationScoped": true` limita el token a esa organización: consulte [SCIM con alcance de organización](scim#organization-scoped-scim). Sin un `organizationId` da `400 invalid_request`.

### Listar tokens {#list-tokens}

```
GET /api/v1/scim/tokens?clientId=client-id
```

Devuelve los metadatos del token (ID, fecha de creación) sin el valor del token en bruto. Cada token muestra `organizationScoped`, `true` o `false`.

### Revocar un token {#revoke-token}

```
DELETE /api/v1/scim/tokens/{tokenId}?clientId=client-id
```

## Tokens {#tokens}

### Suplantar a un usuario {#impersonate-user}

```
POST /api/v1/token?clientId=client-id&userId=user-id&scopes=openid%20profile
```

Emite tokens (de acceso, de actualización y, cuando se solicita `openid`, id token) en nombre de un usuario sin necesidad de sus credenciales. Útil para pruebas y soporte. Los parámetros se pasan como cadenas de consulta.

| Parámetro de consulta | Obligatorio | Descripción |
|---|---|---|
| `clientId` | Sí | El cliente para el que se emiten los tokens. La duración de los tokens procede de la configuración de este cliente. |
| `userId` | Sí | El usuario que se suplanta. |
| `scopes` | No | Lista de ámbitos **separados por espacios** (codifique los espacios en la URL). Si se omite, se usan los `AllowedScopes` del cliente. |

Restricciones:

- Los ámbitos se limitan a los `AllowedScopes` del cliente; solicitar cualquier ámbito que el propio cliente no podría solicitar devuelve `400 invalid_scope`.
- El ámbito de administración (`AdminApi:Scope`, por defecto `authagonal-admin`) **no** puede emitirse a través de este endpoint; solicitarlo devuelve `403 forbidden_scope`. Esto impide que un token de administración (posiblemente de duración limitada) emita un token de acceso o de actualización de administración de larga duración.
- Una solicitud cuya organización no se puede determinar devuelve `400 access_denied` o `400 account_selection_required`.

La respuesta es una respuesta de token estándar con `access_token`, `refresh_token`, `id_token` opcional, `expires_in` y el `scope` concedido (separado por espacios).

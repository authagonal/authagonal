---
layout: default
title: Aprovisionamiento SCIM 2.0
nav_order: 13
locale: es
---

# Aprovisionamiento SCIM 2.0

Authagonal admite SCIM 2.0 (System for Cross-domain Identity Management) para el aprovisionamiento automatizado de usuarios desde proveedores de identidad empresariales como Microsoft Entra ID, Okta y OneLogin.

## Descripción general {#overview}

SCIM es un protocolo de aprovisionamiento entrante: su proveedor de identidad envía a Authagonal los cambios de usuarios y grupos. Esto complementa el aprovisionamiento saliente TCC (Try-Confirm-Cancel) ya existente, que envía usuarios a las aplicaciones descendentes.

**Operaciones admitidas:**
- CRUD de usuarios (creación, lectura, actualización y eliminación: desactivación lógica o, en el [alcance de organización](#organization-scoped-scim), retirada de la organización)
- CRUD de grupos con gestión de miembros
- Filtrado (operadores `eq` y `co` sobre `userName`, `externalId`, `displayName`)
- Paginación: basada en cursor (`cursor`/`nextCursor`) tanto en usuarios como en grupos; `startIndex` se sigue aceptando en grupos, y en los usuarios con alcance de organización, para los clientes existentes, pero no se anuncia
- PATCH para actualizaciones parciales (incluida la desactivación con `active=false`)
- Asignación de grupos a roles resuelta al emitir el token

**No admitido:** operaciones masivas, ordenación, ETags, gestión de contraseñas mediante SCIM.

Un token está limitado a su cliente SCIM: un usuario o grupo creado por un cliente es invisible (404) para todos los demás. En cambio, una credencial [con alcance de organización](#organization-scoped-scim) está limitada a una organización.

## Generar un token SCIM {#generating-a-scim-token}

Los endpoints de SCIM se autentican con tokens Bearer estáticos, o con el token de un [emisor externo](#external-issuers). Genere los tokens mediante la API de administración:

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

La respuesta incluye el token en bruto **una sola vez**. Se almacena como hash SHA-256 y no se puede recuperar después, así que guárdelo de forma segura:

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

Omita `expiresInDays` (o pase `0`) para obtener un token que no caduca.

### Etiquetar con una organización a los usuarios de un conector {#tagging-a-connectors-users-with-an-organization}

`organizationId` es opcional. Cuando se establece, cada usuario aprovisionado mediante ese token se escribe con ese
`OrganizationId`, que se emite como el claim `org_id` en sus tokens. SCIM no ofrece a un conector ninguna forma
de indicar cuál de sus clientes está sincronizando: el SCIM básico no define ningún atributo de organización, y la
extensión empresarial no está implementada (consulte *Compatibilidad de esquemas* más abajo). Vincularlo a la credencial
resuelve la cuestión sin necesidad de un cliente OAuth por cada cliente.

Si lo omite, los usuarios quedan sin etiquetar, que es como se comportaban todos los tokens antes de que esto existiera. Nunca se
deriva nada del id del cliente.

Dos reglas:

- **Solo en la creación.** Una sincronización posterior mediante un token con otra etiqueta no vuelve a etiquetar una cuenta existente.
- **Va antes del aprovisionamiento.** Una respuesta `/try` de TCC solo rellena una organización que todavía esté vacía
  (consulte [Aprovisionamiento](provisioning.md)), por lo que prevalece una vinculación explícita de la credencial, y la carga de `/try`
  lleva el valor vinculado para que una aplicación descendente pueda ver de qué cliente procede la sincronización.

Cuando `organizationId` designa una [organización](organizations) existente, la creación también escribe una pertenencia `active` a ella (sin roles) y registra en la auditoría `scim.organization_member_added`, de modo que después la barrera de pertenencia de la organización no le niega un token al usuario. Un id que no designa ninguna organización se queda en una simple etiqueta `org_id`, que es lo que hacen los tokens emitidos antes de que existieran las organizaciones. Al igual que la etiqueta, la pertenencia solo se escribe en la creación.

> **Etiquetar no es aislar.** La propiedad se aplica por **cliente**, no por token. Dos tokens emitidos
> para el mismo cliente son una identidad con dos secretos, y cada uno puede leer, renombrar, desactivar y
> eliminar lo que haya creado el otro. Eso no es un problema cuando una sola parte los tiene todos. Si conectores
> que no confían entre sí tienen cada uno el suyo, asigne a cada uno su propio cliente y mantenga los tokens con alcance de cliente.
> Los tokens con [alcance de organización](#organization-scoped-scim) solo aíslan a los conectores cuando pertenecen a
> organizaciones distintas: dos de la misma organización comparten todos los miembros y grupos, sea cual sea el cliente para el que se emitió cada uno.

### Limitar qué identidades puede crear un conector {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` es el único control sobre **qué** usuarios puede aprovisionar una credencial SCIM. Establézcalo.

Si lo omite, obtiene un token sin restricciones, y sin restricciones es más amplio de lo que parece. Un usuario creado por un token con alcance de cliente se
escribe con `EmailConfirmed = true` (la dirección se considera demostrada desde ese momento), de modo que un
conector sin restricciones puede crear `ceo@some-other-company.example` como una cuenta preverificada. Cuando el
propietario real inicia sesión más tarde mediante federación, un registro sin inicios de sesión externos existentes se adopta en lugar de
rechazarse, por lo que su inicio de sesión queda vinculado a esa cuenta; y como `ScimProvisionedByClientId` sigue designando al
conector que la creó, ese conector conserva la propiedad completa del objeto: puede leer el perfil, renombrar
el `userName`, desactivarlo (lo que revoca todas las concesiones) o eliminarlo, lo que purga las passkeys del usuario y sus
pertenencias a grupos y marca la fila con un tombstone, de modo que el conector legítimo de ese dominio recibe 404 en todas las
operaciones.

Un token que omite el campo registra una advertencia en el momento de emitirse, con el id del token.

Proporcione dominios sin más (`acme.example`, no `@acme.example`, y no una dirección). Un valor que nunca podría coincidir se
rechaza en lugar de almacenarse, porque un límite que no permite nada se ve exactamente igual que un conector mal configurado.

Los operadores también pueden establecer un límite en la configuración:

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

Los dos se **intersecan**, y una lista vacía en cualquiera de las dos fuentes significa "esta fuente no impone ningún límite". Así, si
ambas están vacías, no hay restricción; si solo hay una, se aplica por sí sola; y cuando ambas están establecidas, solo se
permiten los dominios presentes en las dos: emitir un token puede reducir el límite configurado por un operador, pero nunca ampliarlo.
Si ambas están establecidas y no comparten ningún dominio, el token no permite ninguna dirección, y la emisión de un token así se rechaza
con `400 invalid_request`. (Cuando cambia el límite configurado, un token emitido antes solo se rechaza para cualquier dirección si tiene un límite propio que no comparte ningún dominio con el nuevo; en caso contrario sigue funcionando, para los dominios que permiten ambos límites o, si solo está definido uno de los dos, para ese.)

Se aplica por igual en la creación, en `PUT` y en `PATCH`, de modo que un cambio de nombre no puede trasladar una cuenta a un dominio que la credencial
no tiene permitido aprovisionar.

### Listar tokens {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### Revocar un token {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## Configurar su proveedor de identidad {#configuring-your-identity-provider}

### URL del inquilino {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### Autenticación {#authentication}

Use **OAuth Bearer Token** con el token generado anteriormente, o acepte el propio token del proveedor de identidad ([Emisores externos](#external-issuers)).

### Microsoft Entra ID {#microsoft-entra-id}

1. En Azure portal, vaya a **Enterprise Applications** > su aplicación > **Provisioning**
2. Establezca Provisioning Mode en **Automatic**
3. Introduzca Tenant URL: `https://your-instance/scim/v2`
4. Introduzca Secret Token: el token en bruto del paso de generación
5. Haga clic en **Test Connection** para comprobar la conexión
6. Configure las asignaciones de atributos (consulte más abajo)

### Okta {#okta}

1. En la consola de administración de Okta, vaya a **Applications** > su aplicación > **Provisioning**
2. Habilite **SCIM connector**
3. Establezca Base URL: `https://your-instance/scim/v2`
4. Establezca Authentication Mode: **HTTP Header**
5. Introduzca el token Bearer

### OneLogin {#onelogin}

1. En la administración de OneLogin, vaya a **Applications** > su aplicación > **Provisioning**
2. Habilite el aprovisionamiento
3. Establezca SCIM Base URL: `https://your-instance/scim/v2`
4. Establezca SCIM Bearer Token

## Endpoints de SCIM {#scim-endpoints}

| Método | Ruta | Descripción |
|--------|------|-------------|
| GET | `/scim/v2/Users` | Listar/filtrar usuarios |
| GET | `/scim/v2/Users/{id}` | Obtener un usuario |
| POST | `/scim/v2/Users` | Crear un usuario |
| PUT | `/scim/v2/Users/{id}` | Reemplazar un usuario |
| PATCH | `/scim/v2/Users/{id}` | Actualización parcial |
| DELETE | `/scim/v2/Users/{id}` | Tombstone (desactiva; un GET posterior devuelve 404). En el alcance de organización, quita al miembro |
| GET | `/scim/v2/Groups` | Listar/filtrar grupos |
| GET | `/scim/v2/Groups/{id}` | Obtener un grupo |
| POST | `/scim/v2/Groups` | Crear un grupo |
| PUT | `/scim/v2/Groups/{id}` | Reemplazar un grupo |
| PATCH | `/scim/v2/Groups/{id}` | Añadir/quitar miembros |
| DELETE | `/scim/v2/Groups/{id}` | Eliminar un grupo |
| GET | `/scim/v2/ServiceProviderConfig` | Capacidades |
| GET | `/scim/v2/Schemas` | Definiciones de esquema |
| GET | `/scim/v2/ResourceTypes` | Tipos de recurso |

Cada endpoint también está asignado sin el segmento `/v2` (por ejemplo, `/scim/Users`) para los proveedores de identidad que añaden su propia ruta. Los endpoints de descubrimiento (`ServiceProviderConfig`, `Schemas`, `ResourceTypes`, y las URL base `/scim/` y `/scim/v2/` sin más, que devuelven el ServiceProviderConfig) son anónimos; todo lo demás requiere un token Bearer de SCIM.

Los endpoints de usuarios y grupos tienen un límite de 200 solicitudes por minuto por cliente SCIM, o por organización en el alcance de organización; las solicitudes que lo superan reciben un error SCIM con el estado `429`.

## Asignación de atributos {#attribute-mapping}

### Atributos de usuario {#user-attributes}

| Atributo SCIM | Campo de Authagonal |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (o, en su defecto, `locale`) | `Locale` |

### Atributos de grupo {#group-attributes}

| Atributo SCIM | Campo de Authagonal |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### Compatibilidad de esquemas {#schema-support}

Solo `User` y `Group` del núcleo de SCIM 2.0 (RFC 7643). Las tablas anteriores son el conjunto completo admitido.

La **extensión de usuario empresarial no está implementada**, por lo que `employeeNumber`, `costCenter`, `organization`,
`division`, `department` y `manager` se aceptan y se ignoran en lugar de almacenarse, por igual en la creación, el reemplazo y
PATCH. Entra y Okta asignan varios de ellos en sus asignaciones de atributos predeterminadas, por lo que no es necesario quitarlos
de un conector estándar. (Antes de 0.27.0, un PATCH que llevara uno se rechazaba ENTERO con
`400 invalidPath`, lo que hacía fallar todas las sincronizaciones incrementales mientras las creaciones funcionaban, y podía dejar bloqueado un
desaprovisionamiento `active: false` detrás de un atributo sin relación.)

La flexibilización es limitada: una ruta BÁSICA mal escrita, como `name.givenNam`, sigue respondiendo `400` a un token con alcance de cliente, y
los atributos de solo lectura (`id`, `meta`, `groups`) mantienen su rechazo por `mutability`.

Una operación PATCH sin `path` aplica todos los atributos anteriores que nombre su `value`, incluidos `emails` (cuando no se indica `userName`), `displayName` (cuando no se indica ni `name.givenName` ni `name.familyName`) y los nombres escritos como `name.givenName`. Un atributo de un valor así que el servidor no conoce, incluido uno mal escrito, se ignora: el resto del valor se aplica y la respuesta es `200`. A un atributo básico mal escrito o desconocido nombrado en un `path` se le responde en cambio `400 invalidPath`, excepto en un usuario bajo un token con alcance de organización, que también allí lo ignora. En un `add` sin `path`, una entrada de `emails` cambia la dirección de la cuenta solo si es principal, de tipo `work` o sin tipo; otra dirección la deja como está. Un valor de `emails` que no nombra ninguna dirección (una cadena o una matriz vacías, o entradas cuyo `value` falta, es `null` o está vacío) deja la dirección como está, y el resto de la operación se aplica. Un atributo de cadena (`userName`, `externalId`, las partes del nombre, `displayName`, `preferredLanguage`, `locale`) con un valor que no es una cadena, un `emails` que no es ni una cadena ni una matriz, una entrada de `emails` que no es un objeto, y una entrada de `emails` con un `value` de otro tipo se rechazan con 400 `invalidValue`, con o sin `path`. `null` es distinto: para `emails` o un atributo de cadena se ignora en una operación sin `path`, y se rechaza con 400 cuando un `path` nombra el atributo. `active` con valor `null` se rechaza con 400 en ambos casos. Los `members` de un grupo solo los cambia una operación cuyo `path` los nombre, y ahí una entrada que no es un objeto se rechaza con 400 `invalidValue`.

Tenga en cuenta que el atributo empresarial `organization` **no** se convierte en el `org_id` del usuario. Ese valor lo
afirma el propio proveedor de identidad del cliente, mientras que la vinculación de la credencial descrita arriba la establece el
operador; use en su lugar `organizationId` en el token.

## Detalles de comportamiento {#behavior-details}

### Creación de usuarios {#user-creation}
- Los usuarios aprovisionados por SCIM se crean con `EmailConfirmed = true` (solo SSO, sin contraseña).
- El campo `ScimProvisionedByClientId` registra qué cliente SCIM creó al usuario.
- Si el cliente tiene `ProvisioningApps` configurado, el aprovisionamiento TCC se desencadena automáticamente. Si el aprovisionamiento rechaza al usuario, la creación SCIM se revierte y la respuesta es un `400` de SCIM con `scimType: invalidValue` y un mensaje fijo (el texto propio de la aplicación descendente no se reenvía deliberadamente al cliente SCIM).
- Crear un usuario cuyo `userName` o `externalId` ya existe devuelve un conflicto `409` de SCIM. Los cambios de correo electrónico mediante PUT o PATCH se comprueban del mismo modo. Además, una dirección cambiada tiene que [demostrarse](#a-change-of-address) antes de que la cuenta vuelva a abrirse.

La creación y la desactivación de usuarios descritas aquí son las de un token con alcance de cliente. Para el otro tipo, consulte [SCIM con alcance de organización](#organization-scoped-scim).
- El índice de `externalId` se escribe después de la cuenta. Una solicitud que se detuvo entre ambos se completa enviándola de nuevo: un `PUT` o `PATCH` como siempre, y un `POST` aunque siga respondiendo `409` por el `userName`. Si otra cuenta toma el `externalId` entre la comprobación y esa escritura, la respuesta es `409` y la cuenta vuelve a quedar como estaba, antes de revocar ningún grant, ejecutar ningún hook o escribir ninguna entrada de auditoría. Una solicitud que no cambia el `externalId` no se rechaza por él: si su fila del índice se perdió y otra cuenta la toma en ese momento, la solicitud se ejecuta y el índice se queda con la otra cuenta. Un `PUT` o `PATCH` que deja la cuenta desactivada revoca sus grants, también si ya lo estaba. Un `GET` filtrado por `externalId eq` solo responde cuando ese índice y la cuenta coinciden. Si algo distinto de SCIM cambió el `externalId` de la cuenta (por ejemplo, una nueva ejecución de la migración), no encuentra nada, ni con el valor antiguo ni con el nuevo, hasta que un `PUT` que envíe el valor nuevo, o cualquier `PATCH`, escriba el índice.

### Desactivación de usuarios {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` marca el recurso con un **tombstone**: desactiva al usuario, conserva el registro local y establece `ScimDeletedAt`. Un `GET /scim/v2/Users/{id}` posterior devuelve **404**, como exige RFC 7644 §3.6 ("the service provider MUST return a 404 for all operations associated with the previously deleted resource"). No confirme un desaprovisionamiento volviendo a leer el recurso y esperando `active: false`. La lectura devuelve 404, y eso es el éxito.
- El registro se conserva en lugar de borrarse para que se pueda volver a crear a una persona recontratada: el tombstone libera el `userName`/`externalId` que necesita un recurso nuevo, mientras que la cuenta local, su historial de auditoría y sus pertenencias a grupos se conservan.
- `PATCH` con `active = false` también desactiva al usuario.
- Los usuarios desactivados no pueden iniciar sesión mediante contraseña, SAML ni OIDC.
- Todas las concesiones (tokens de actualización, sesiones) se revocan al desactivar.
- El desaprovisionamiento de las aplicaciones descendentes solo lo desencadena `DELETE`; una desactivación mediante `PATCH` revoca las concesiones pero no toca las aplicaciones descendentes.
- Borrar la propia cuenta (API de administración, purga) elimina las filas del índice de `externalId` vinculadas a ella, de modo que el `externalId` puede volver a usarse.

### Filtrado {#filtering}
Se admite la gramática de filtros completa de RFC 7644 §3.4.2.2.

**Operadores:** `eq`, `ne`, `co`, `sw`, `ew`, `gt`, `ge`, `lt`, `le` y `pr` (presencia).
**Lógicos:** `and`, `or`, `not (...)`, con agrupación entre paréntesis. `and` tiene mayor precedencia que `or`.
**Rutas:** subatributos (`name.givenName`), atributos multivalor (`emails.value`), rutas de valor (`emails[type eq "work"].value`) y nombres con prefijo URN (`urn:ietf:params:scim:schemas:core:2.0:User:userName`).

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

La semántica sigue la RFC: la comparación de cadenas no distingue mayúsculas de minúsculas, un atributo multivalor coincide cuando coincide cualquiera de sus elementos, y un atributo ausente hace falsa cualquier comparación excepto `ne`. Una entrada que no es un filtro SCIM válido se rechaza con `400` y `scimType: invalidFilter`, indicando el problema.

**Rendimiento.** `userName eq` y `externalId eq` (las búsquedas que Entra y Okta emiten antes de cada creación o actualización) se resuelven mediante búsquedas puntuales indexadas en lugar de un recorrido del listado, por lo que siguen siendo rápidas con cualquier número de usuarios. Cualquier otro filtro se evalúa, de forma acotada, mientras se paginan los usuarios del cliente: los datos personales de los usuarios están cifrados en reposo y solo se pueden buscar mediante índices ciegos, por lo que los predicados más complejos no se pueden delegar al almacenamiento. Con la paginación por cursor, `totalResults` se **omite** mientras `nextCursor` está presente, y es el total exacto cuando `nextCursor` está ausente. Consulte Paginación.

### Paginación {#pagination}
Los listados de usuarios usan **paginación por cursor**. Cada página de `GET /scim/v2/Users` devuelve una propiedad `nextCursor` en la respuesta del listado; devuélvala como `?cursor=` para obtener la página siguiente. Cuando `nextCursor` está ausente, el listado está completo. El tamaño de página se controla con `count` (100 por defecto, 200 como máximo).

Con un token con alcance de cliente, solicitar un `startIndex` mayor que 1 en el endpoint Users devuelve un error `400` que le remite a la paginación por cursor; no se ofrece la paginación por desplazamiento más allá de la primera página. `totalResults` se **omite por completo** mientras `nextCursor` está presente, y solo lleva el total exacto en la última página. Deliberadamente no informa del tamaño de la página devuelta: un cliente de sincronización que leía `totalResults`, veía que era igual al número de recursos que acababa de recibir y concluía que tenía todo el directorio, leía de menos el inquilino sin darse cuenta. Controle el bucle con `nextCursor`, nunca con `totalResults`, y trate un `totalResults` ausente como "todavía desconocido", no como cero.

**Los listados de grupos también se paginan por cursor.** `GET /scim/v2/Groups` devuelve un `nextCursor` tanto en su forma filtrada
como en la no filtrada; sígalo del mismo modo. `startIndex` se sigue aceptando en Groups para los clientes que ya lo
usan, pero **no se anuncia** en `ServiceProviderConfig` y no se debe depender de él: `pagination.index` es una
afirmación sobre el proveedor, no sobre una colección concreta, y `/Users` no lo admite, de modo que el único valor
cierto en todas partes es `false`. Use cursores, que funcionan en ambas.

Un listado de grupos filtrado recorre ventanas acotadas en lugar de materializar todo el inquilino, por lo que puede devolver
una página vacía aunque todavía haya coincidencias más adelante. Cuando eso ocurre, devuelve un `nextCursor` y **omite**
`totalResults`: una página vacía con cursor significa "siga", y una página vacía sin cursor significa que el
conjunto filtrado está realmente vacío. No trate la primera página vacía como el final de la colección.

`count=0` devuelve `totalResults` sin recursos (RFC 7644 §3.4.2.4) en ambas colecciones, y un `count`
negativo se rechaza con un `400` en lugar de ajustarse.

### Pertenencia a grupos mediante PATCH {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` acepta las formas de pertenencia que envían realmente los principales proveedores de identidad:

- **Añadir miembros:** `op: "add"` con `path: "members"` y una matriz de valores de objetos `{ "value": "user-id" }`. Los duplicados se ignoran.
- **Reemplazar miembros:** `op: "replace"` con `path: "members"` sustituye toda la pertenencia por la matriz proporcionada.
- **Quitar un miembro concreto (matriz de valores):** `op: "remove"` con `path: "members"` y una matriz de valores con los ids de los miembros que se quitan (la forma que envía Entra ID).
- **Quitar un miembro concreto (filtro de ruta):** `op: "remove"` con `path: 'members[value eq "user-id"]'`, con el id en el filtro de ruta y sin valor (la forma que envía Okta para desaprovisionar).
- **Quitar todos los miembros:** `op: "remove"` con `path: "members"` y sin valor vacía el grupo.

Un valor de `members` que no sea un array se rechaza con `400 invalidValue`.

Un `PUT` o `PATCH` de un grupo que se borra mientras se aplica la solicitud responde `404` y no recupera el grupo.

### Asignación de grupos a roles {#group-to-role-mapping}
La pertenencia a un grupo SCIM puede conceder roles de aplicación. Las asignaciones son una fila por cada par (grupo, rol), y un grupo puede conceder varios roles. Se resuelven al **emitir el token**: los roles efectivos de un usuario son sus roles asignados directamente más los roles de cada grupo con asignación de roles al que pertenece, de modo que añadir o quitar un miembro de un grupo surte efecto en el siguiente token sin tocar el registro del usuario. Un almacén de asignaciones vacío no tiene ningún efecto.

Las asignaciones se persisten mediante `IScimGroupRoleMappingStore` (implementado por los proveedores de almacenamiento de Azure y AWS; en caso contrario se registra una implementación predeterminada en memoria) y se gestionan desde la superficie de administración de la aplicación host, no mediante la propia API de SCIM.

Opcionalmente, un cliente con `IncludeGroupsInTokens` habilitado también recibe los nombres para mostrar de los grupos SCIM del usuario como claim `groups` en los tokens emitidos.

## SCIM con alcance de organización {#organization-scoped-scim}

Una credencial con alcance de organización aprovisiona una sola [organización](organizations). Sus usuarios son los miembros de esa organización, y sus grupos pertenecen a ella. En el resto de esta página, donde los dos tipos difieren, el texto describe un token con alcance de cliente.

### Alcance {#scope}

| Credencial | Cómo se crea | Limitada a |
|---|---|---|
| Un token de la biblioteca que es `organizationScoped` | `POST /api/v1/scim/tokens` | su `organizationId` |
| Un token de un [emisor externo](#external-issuers) | lo firma el proveedor de identidad | la organización que tiene su inquilino |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationScoped` sin un `organizationId` da `400 invalid_request`. Un `organizationId` que no designa ninguna organización da `400 unknown_organization`.
- Un token con solo un `organizationId` **no** tiene alcance de organización. [Etiqueta](#tagging-a-connectors-users-with-an-organization) lo que crea y la propiedad sigue siendo por cliente. Un token emitido antes de que existiera `organizationScoped` no tiene alcance de organización.
- Cada token listado muestra `organizationScoped`.
- El valor de un token con alcance de organización empieza por `authagonal_org_`, y un nodo en v0.32.0 o anterior le responde `401`.

Las dos credenciales ven los mismos miembros y los mismos grupos de su organización, y nada de ninguna otra. Un token con alcance de cliente nunca ve una cuenta ni un grupo creados por uno con alcance de organización.

Un token de la biblioteca con alcance de organización sigue teniendo su `clientId`, de modo que sus `allowedEmailDomains` y `Scim:Clients:{clientId}:AllowedEmailDomains` siguen limitando `userName` y `email`: un `POST` fuera de ellos da `400`, y un `PUT` o un `PATCH` no saca una dirección de ellos. El token de un emisor externo no tiene ese límite.

| Status | Cuándo |
|---|---|
| `401` | el token es desconocido, está revocado o ha caducado; su cliente no existe o está deshabilitado; su organización ya no existe; un token externo no supera una comprobación, o ninguna organización tiene su inquilino |
| `403` | la organización está deshabilitada |
| `429` | más de 200 solicitudes en un minuto para una organización, sumando todas sus credenciales |
| `503` | no se pueden leer las claves del emisor o un almacén; `Retry-After: 30` |

### Emisores externos {#external-issuers}

Un proveedor de identidad puede enviar su propio token de acceso en lugar de un token de la biblioteca. Indique los emisores que acepta en `Scim:ExternalIssuers`. Este ejemplo acepta los tokens v1 de Microsoft Entra:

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

Tome los valores de `Audiences` y `appid` de un token que envíe su directorio.

| Clave | Significado |
|---|---|
| `Name` | Obligatorio, único sin distinguir mayúsculas de minúsculas. La configuración de una organización designa al emisor con él. |
| `MetadataAddress` | Obligatorio. La dirección `https` del documento de metadatos de OpenID que designa las claves de firma. |
| `Issuer` | Obligatorio. El `iss` esperado, con `{tenantid}` exactamente una vez. |
| `Audiences` | Al menos uno. El token debe llevar uno de ellos. |
| `TenantClaim` | El claim que contiene el id de inquilino. Por defecto `tid`. |
| `RequiredClaims` | Claims que el token debe llevar, cada uno con el único valor permitido. |
| `AllowDelegatedTokens` | Por defecto `false`: se rechaza un token emitido para una persona que ha iniciado sesión, sea un token de acceso o un ID token. |

El host no arranca con una entrada incompleta ni con una clave mal escrita en `Scim:ExternalIssuers`.

Un token se acepta cuando se cumple todo lo siguiente:

- está firmado por una de las claves del emisor con `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES256`, `ES384` o `ES512`;
- tiene un `exp`, está vigente y lleva uno de los `Audiences`;
- `iss` es igual a `Issuer` con el claim de inquilino del propio token en lugar de `{tenantid}`;
- salvo que `AllowDelegatedTokens` esté activado, no tiene `scp` y demuestra ser el token propio de una aplicación: no tiene `nonce`, y o bien indica `idtyp: app`, o bien nombra un cliente (`appid`, `azp` o `client_id`) y su `sub` falta, es ese cliente, o coincide con su `oid` sin que el token tenga un claim `scope`. Para un proveedor cuyos tokens de aplicación no encajen en ninguno de los dos casos, active `AllowDelegatedTokens` junto con unos `RequiredClaims` que solo lleve el token de la aplicación;
- todos los claims de `RequiredClaims` coinciden.

Establezca `RequiredClaims`. Sin él, se acepta cualquier aplicación que pueda obtener un token así para un inquilino que tenga una organización.

Las claves de firma se guardan en caché durante `Cache:OidcDiscoveryCacheMinutes`. Un id de clave desconocido hace que se vuelvan a obtener, como máximo una vez cada 30 segundos. Si no se pueden obtener, las claves en caché siguen sirviendo hasta 24 horas.

### Configuración de la organización {#organization-settings}

Una organización indica qué inquilinos son suyos, y cómo se corresponden los nombres de su directorio con los roles, en `/api/v1/organizations/{id}/scim` (la [API de administración](admin-api#scim-settings) recoge las rutas y los códigos de error):

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Un inquilino de un emisor pertenece a una sola organización. Un cambio se aplica a la siguiente solicitud SCIM en todas las instancias.

### Miembros {#members}

- `GET /scim/v2/Users` lista todos los miembros de la organización, sea cual sea la forma en que se incorporaron. `active` es `true` cuando la pertenencia está `active` y la cuenta no está cerrada.
- La pertenencia guarda, en `scim`, cómo llama el directorio a la persona: `userName`, `externalId` y `createdAccount` (SCIM creó la cuenta; un directorio que elimina a la persona y vuelve a crearla lo conserva). La [API de miembros](admin-api#list-members) lo muestra. `userName` en SCIM es ese valor y, si no lo hay, el correo de la cuenta. `refusedUserName` es un nombre que envió el directorio y que no se aplicó ([Cambiar personas](#changing-people)). Cuando una solicitud ha cambiado los `roles` de la persona, `roleNames` guarda los nombres que asignó el directorio: al quitar uno solo se retira lo que no da ningún otro nombre asignado.
- `userName eq` compara con ese valor, después con el correo y después con un `userName` que la pertenencia recuerda como rechazado (`scim.refusedUserName`, véase [Cambiar personas](#changing-people)), sin distinguir mayúsculas de minúsculas. `externalId eq` compara exactamente con ese valor.
- `startIndex` y `count` funcionan (por defecto 100, máximo 200; `count=0` devuelve solo el total), y `cursor` también. `totalResults` es siempre el total.

### Añadir personas {#adding-people}

`POST /scim/v2/Users` responde `201` cuando crea una cuenta, añade una existente o vincula a un miembro que el directorio no había nombrado antes.

- `userName` es obligatorio. Su dominio debe ser un [dominio verificado](organizations#verified-domains-and-automatic-membership) de esta organización, o un subdominio que ninguna otra organización haya verificado. En caso contrario: `400 invalidValue`. Un dominio cuya reclamación ha [caducado](organizations#re-checking-a-verified-domain) no admite a nadie nuevo, tampoco en un subdominio que no esté verificado por sí mismo, así que un usuario que no sea ya un miembro activo o suspendido de la organización también es `400 invalidValue`, mientras que un miembro que el directorio aún no ha nombrado queda vinculado. Una dirección del dominio no se confirma ni es motivo para incorporar una cuenta de otro lugar.
- El correo de la cuenta es el correo principal y, si no lo hay, el de trabajo y, si tampoco, `userName`. La regla de dominio para `userName` de arriba no se aplica a esta dirección: una cuenta nueva puede tener una ajena a los dominios verificados de la organización, o de un dominio caducado.
- Una cuenta existente con ese correo se incorpora. El resultado es `409 uniqueness` si la cuenta no es miembro, su correo no está en el dominio de esta organización y no se creó para esta organización. Se puede volver a añadir a quien el directorio tenía vinculado cuando un administrador lo eliminó.
- Una cuenta existente que nunca confirmó su correo pierde, justo antes de que el directorio de esta organización la vincule por primera vez, todo lo que antes permitía iniciar sesión en ella: contraseña, segundos factores, inicios de sesión externos, sesiones y grants. Cuando un inicio de sesión de empresa retirado de este modo envía una dirección distinta de la de la cuenta, el siguiente inicio de sesión de la persona con él no encuentra ni el login ni la cuenta y crea una segunda cuenta (con las cuentas just-in-time desactivadas se rechaza con `access_denied`). La forma de volver atrás es [vincular el identificador](admin-api#link-external-identity) a la primera cuenta (`POST /api/v1/profile/{userId}/identities`, con el `provider` y el `providerKey` que la segunda cuenta muestra en `externalLogins`). La cuenta registra que fue [adoptada](self-service-sso#adopting-an-account-that-never-confirmed-its-email), así que eliminar a una persona adoptada de este modo y volver a darla de alta no quita nada, y tampoco volver a añadir a quien un administrador eliminó mientras el directorio la tenía vinculada. Una cuenta vinculada por una versión anterior no lleva ese registro: si la organización tampoco lo tiene (el `DELETE` borró la pertenencia, o un administrador quitó o añadió a la persona antes de esta versión), la siguiente alta cuenta como la primera. Un alta que las aplicaciones rechazan no cambia nada. Para una persona invitada a esta organización que aún no ha aceptado, el enlace de invitación sigue funcionando, salvo que la cuenta tenga además un token de cambio de contraseña sin usar entregado por un inicio de sesión: ese se elimina y el enlace con él, así que vuelva a enviar la invitación.
- Un miembro que ya está vinculado da `409`. También un `userName` o un `externalId` que tenga otro miembro de esta organización. La excepción es un `PUT` o `PATCH` que desactiva a la persona; véase más abajo.
- Una cuenta nueva tiene `organizationId` establecido en la organización, salvo que su correo esté en el dominio verificado de otra organización. Su correo solo se da por confirmado si está en el dominio de la organización, o si una aplicación de aprovisionamiento responde `emailVerified`.
- Este directorio nunca cambia el nombre ni el correo de una cuenta en el dominio de otra organización, y no puede mover una cuenta a una dirección así. Una vez eliminada una persona así, volver a añadirla da `409`.
- Omitir `active` significa `true` para alguien que se está añadiendo. Acepta un booleano o las cadenas `"True"` y `"False"`.

### Cambiar personas {#changing-people}

`PUT` y `PATCH` sobre alguien que no es miembro dan `404`.

- `active: false` suspende la pertenencia; `active: true` la pasa a `active`.
- `active: true`, mediante `PUT` o `PATCH`, sobre alguien que todavía no es un miembro activo o suspendido exige lo que exige el `POST`, de la dirección actual de la cuenta, de cualquier `userName` que conserve la pertenencia (incluido uno rechazado) y del que dé la solicitud: cada uno debe estar en un dominio que esta organización haya verificado (decide el dominio verificado más específico, así que un subdominio verificado por otra organización no es de esta), que admitan los dominios propios del token y cuya reclamación no haya [caducado](organizations#re-checking-a-verified-domain). En caso contrario, `400 invalidValue`, como en el `POST`. Esto incluye a quien fue invitado y no ha aceptado, y a quien quedó suspendido por un alta que no admitió a nadie. Desactivar a una persona así mientras alguna de esas comprobaciones la rechaza la deja como alguien que nunca fue admitido, y un `POST` posterior que no mencione `active` la mantiene desactivada. Vincularla después, con un `PUT` o con un `PATCH` de `externalId` o `userName`, no cambia eso, y tampoco que se vuelva a indicar que está desactivada. Así, a quien fue invitado en una dirección fuera de los dominios de esta organización y después vinculado por el directorio, el directorio no lo activa: un `PUT` o `PATCH` de `active: true` devuelve `400`, y un `POST`, `409`. Pasa a estar activo al aceptar la invitación, o cuando un administrador lo activa. Una vez que el directorio lo ha desactivado, la invitación ya no puede aceptarse y solo un administrador lo activa. Un `DELETE` elimina la pertenencia: después, aceptar la invitación ya no lo convierte en miembro, un `POST` sigue devolviendo `409` y un administrador tiene que volver a añadirlo. Quien fue desactivado y es miembro (entre ellos, alguien a quien el directorio creó, o invitó, y desactivó mientras esas comprobaciones se cumplían) sigue siendo miembro: `active: true` vuelve a activarlo sin esas comprobaciones, aunque su dominio haya caducado desde entonces. Es intencionado: volver a activar a un miembro no es una nueva admisión. Un cambio de dirección dentro de un dominio caducado deja la nueva dirección sin confirmar, también en el caso de un miembro: véase [nueva comprobación de un dominio verificado](organizations#re-checking-a-verified-domain).
- `PUT` borra el nombre, el idioma y el `externalId` que omite; `PATCH` los conserva. Ninguno de los dos borra `userName`, y los roles solo cambian cuando se envía `roles`.
- `PATCH` admite `add` y `replace`, con o sin `path`, `remove` solo con `path`, y rutas filtradas como `emails[type eq "work"].value`. Quitar `userName` o `active`, o escribir `id`, `meta` o `groups`, da `400 mutability`.
- El correo sigue a un `userName` nuevo solo cuando el `userName` anterior era el correo. Si entonces la dirección no se cambia (la persona no ha aceptado una invitación, la reclamación de un dominio ha caducado, otra de las reglas siguientes o los dominios del propio token la rechazan), tampoco se guarda ese `userName`: la respuesta muestra el anterior, y la misma solicitud enviada cuando el motivo haya desaparecido cambia la dirección. La pertenencia recuerda el nombre rechazado como `scim.refusedUserName`, de modo que un directorio que no guarda ningún `externalId` sigue encontrando a la persona: `userName eq` lo encuentra igual que al anterior, y un `POST` con él, o el cambio de otro miembro a él, responde `409`. Un nombre que es la dirección de otra cuenta no se recuerda, y uno que más tarde pasa a ser la dirección de una cuenta deja de coincidir: es de esa persona, y un `POST` con él la crea. Se descarta cuando el nombre se aplica o el directorio envía otro. Cuando la solicitud da un `userName` nuevo junto con un valor de `emails` nuevo y distinto, el `userName` se guarda tal como se envió aunque la dirección no cambie, y la misma solicitud enviada cuando el motivo haya desaparecido cambia la dirección al valor de `emails`. Una dirección que sí cambia tiene que [demostrarse](#a-change-of-address).
- Un `userName`, un `externalId` o un correo que tenga otra persona da `409`. La excepción es un `PUT` o `PATCH` con `active: false`: un `userName` o `externalId` que tiene otro miembro se deja como estaba, igual que un correo que tiene otra cuenta o que no es una dirección válida (sin `400 invalidValue`), el resto de la petición se aplica y la respuesta muestra los valores almacenados.
- `active: true` sobre alguien cuya creación nunca se completó se rechaza como una creación, con `400 invalidValue`, mientras la reclamación de su dominio esté [caducada](organizations#re-checking-a-verified-domain).
- La dirección de alguien con una invitación abierta, de esta organización o de cualquier otra, no se cambia. Una solicitud que la cambiaría no escribe ni el nombre, ni el idioma, ni el correo, y la respuesta muestra lo almacenado. Un directorio nunca cierra una invitación: activar o desactivar a la persona, quitarla y volver a crearla la dejan abierta ([Invitaciones](organizations#invitations) dice qué la cierra).

Una cuenta puede pertenecer a varias organizaciones. Esta organización solo puede escribir el **nombre, el idioma y el correo** cuando el correo de la cuenta, y el nuevo, están en su dominio verificado, o cuando SCIM creó la cuenta para ella, ninguno de los dos correos está en el dominio verificado de otra organización y ninguna otra organización tiene a la persona. En caso contrario, esos cambios se aceptan y no se aplican, y la respuesta muestra lo que tiene la cuenta. `active`, `roles`, `userName` y `externalId` se siguen aplicando. Mientras la reclamación del dominio del correo actual de la cuenta haya [caducado](organizations#re-checking-a-verified-domain), el dominio por sí solo no cambia ninguna dirección: solo se escribe un correo nuevo si SCIM creó la cuenta para esta organización.

La biblioteca no guarda de SCIM atributos empresariales, direcciones, números de teléfono ni foto. Esos, y otros atributos que no guarda, se aceptan y se ignoran.

### Cuentas y `active` {#accounts-and-active}

`Scim:DeactivateAccounts` (por defecto `false`) indica si un directorio también cierra cuentas:

| Solicitud | Desactivado | Activado, para una cuenta que la organización gestiona |
|---|---|---|
| `active: false` | suspende la pertenencia | además cierra la cuenta |
| `DELETE` | elimina la pertenencia | además cierra la cuenta |
| `active: true`, o un `POST` que añade a la persona | pasa la pertenencia a `active` | además abre una cuenta cerrada |

Una cuenta cerrada no puede iniciar sesión, y sus sesiones y concesiones se revocan. **Una cuenta cerrada bloquea a la persona en todas las organizaciones.** La cuenta nunca se elimina.

El **correo** de la cuenta, no su `userName`, decide si la organización la gestiona:

- en el dominio verificado de esta organización: gestionada;
- en el dominio verificado de otra organización: no gestionada, sea cual sea el `userName`;
- en ningún dominio verificado: gestionada solo si la cuenta se creó para esta organización (`createdAccount`, o el `organizationId` de la cuenta). Un host que importe personas debe establecer uno de los dos.

Mientras la reclamación sobre el dominio está [caducada](organizations#re-checking-a-verified-domain), una cuenta que tiene una invitación a esta organización que nadie ha aceptado, y que no se creó para ella, no está gestionada: puede pertenecer al nuevo titular del dominio.

En una cuenta que la organización no gestiona, `active` y `DELETE` solo cambian la pertenencia, y ninguno de los dos abre una cuenta que esté cerrada. La organización abre una cuenta cerrada que sí gestiona, la haya cerrado quien la haya cerrado. Volver a desactivar la opción no abre ninguna. A los tokens con alcance de cliente no les afecta.

`DELETE` además quita a la persona de los grupos de la organización, responde `204` y da `404` cuando se repite. Como al quitarla a través de la API, también se borra el `organizationId` de la cuenta cuando nombra a esta organización y el correo de la cuenta está en uno de los dominios verificados de la organización. En caso contrario el valor se conserva, para que el directorio pueda volver a añadir a la misma persona. Cuando ese valor, o `AllowAutoMembership` en el caso de un correo del dominio, todavía la haría entrar, la pertenencia no se elimina sino que se conserva como [`removed`](organizations#granting-membership): ningún token nombra la organización para esa persona, SCIM y la API de miembros no la muestran, y un inicio de sesión no la vuelve a añadir. (Una organización con `RequireMembershipForTokens` desactivado sigue apareciendo en una solicitud que la pida.) En los demás casos la pertenencia se elimina, y la persona vuelve a ser miembro si más tarde se activa `AllowAutoMembership` o si inicia sesión por la conexión SSO propia de la organización. `DELETE` no llama a ninguna aplicación de aprovisionamiento: una aplicación se entera por el [evento](organizations#organization-events) `organization.member.removed`.

### Comprobación de plazas {#seat-check}

Cuando `active` da de alta a alguien (un miembro nuevo, uno invitado o suspendido, o una cuenta cerrada que se abre), antes se pregunta a todas las aplicaciones de aprovisionamiento: [Admisión en una organización](provisioning#organization-admission). Un rechazo da `400 invalidValue` con el motivo de la aplicación. Cualquier otro fallo da `503`, y la solicitud se puede volver a enviar.

### Roles {#roles}

Los usuarios con alcance de organización tienen `roles`. Un mapa de roles convierte los nombres del directorio en [roles de organización](organizations#organization-scoped-roles). El host establece un valor por defecto para todas las organizaciones:

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- El `roleMap` propio de una organización sustituye por completo a `Scim:RoleMap`. Su `defaultRole` tiene prioridad sobre `Scim:DefaultRole`, y se usa `Member` cuando no se establece ninguno de los dos. Los nombres se comparan sin distinguir mayúsculas de minúsculas. La biblioteca no incluye ningún mapa.
- El directorio gestiona solo los roles que nombra el mapa, y el rol por defecto. Ningún otro rol, como `AccountOwner`, se añade ni se quita nunca.
- Un valor que el mapa no nombra se ignora y se registra. Un miembro que se queda sin ningún rol gestionado recibe el rol por defecto.
- `roles` en una respuesta lista los nombres del mapa correspondientes a los roles que tiene la persona. El primero va marcado como `primary`.
- Un `remove` por filtro admite `roles[value eq "…"]` o `roles[primary eq "…"]`. Cualquier otro filtro es `400 invalidFilter`.

### Grupos {#groups}

- Los grupos pertenecen a la organización. Todas sus credenciales con alcance de organización ven los mismos; cualquier otro grupo da `404`.
- Todos los miembros de un grupo deben ser miembros de la organización. `POST` y `PUT` se rechazan por completo con `400 invalidValue`, nombrando cada miembro rechazado. `PATCH` aplica los demás y después responde `400`.
- `externalId` es único dentro de la organización. `Auth:MaxScimGroupsPerClient` es el número máximo de grupos que puede tener una organización (`403`), y se aplica `Auth:MaxScimGroupMembers`.
- `groupRoles`, en la configuración de la organización, asigna roles al `displayName` de un grupo, sin distinguir mayúsculas de minúsculas. Cuentan como los demás roles del miembro y se guardan separados de ellos: consulte [Roles con alcance de organización](organizations#organization-scoped-roles). Los `roles` de SCIM no los muestran.
- La [asignación de grupos a roles](#group-to-role-mapping) de todo el inquilino nunca lee los grupos de una organización.
- El claim `groups` lista los grupos de una organización solo en un token emitido para esa organización a un miembro `active`.
- A las aplicaciones con `ReceiveGroups` se les pregunta por cada cambio: [Callbacks de grupos](provisioning#group-callbacks).
- `503` significa que ha fallado una aplicación o un almacén. Vuelva a enviar la solicitud.

### Auditoría y eventos {#audit-and-events}

El actor de auditoría es `scim:{clientId}/token/{tokenId}` para un token de la biblioteca y `scim:organization:{orgId}` para uno externo. Las acciones son `scim.organization_member_added`, `scim.organization_member_linked`, `scim.user_created`, `scim.user_replaced`, `scim.user_patched`, `scim.user_deleted`, `scim.group_created`, `scim.group_replaced`, `scim.group_patched` y `scim.group_deleted`, cada una con el id de la organización.

`IAuthHook` se entera de una cuenta nueva y de una modificada, nunca de una eliminación. Los cambios de pertenencia disparan los [eventos de organización](organizations#organization-events). Un cambio solo en `userName` o `externalId` no dispara ninguno, y tampoco una solicitud rechazada.

## Un cambio de dirección {#a-change-of-address}

Un directorio envía la misma solicitud cuando cambia el nombre de una persona y cuando traspasa una cuenta a otra. Por eso, una vez que un `PUT` o `PATCH` de SCIM da a una cuenta otra dirección de correo, nada de lo que la cuenta tenía antes la abre hasta que se demuestre la nueva dirección. Esto vale para un token con alcance de cliente, y para el directorio de una organización allí donde [puede escribir la dirección](#changing-people).

Un cambio de mayúsculas o minúsculas no es un cambio de dirección. Una cuenta devuelta, mientras la nueva dirección sigue sin demostrarse, a la dirección para la que se demostró por última vez se abre como antes. Las sesiones que terminaron siguen terminadas.

Un directorio de un token con alcance de cliente que envía una dirección en `userName` y otra en `emails`, en solicitudes `PATCH` separadas, cambia cada vez la dirección de la cuenta, y cada cambio cierra la sesión de la persona.

### Hasta que se demuestre la dirección {#until-the-address-is-proven}

- Se cierra la sesión de la persona. Los tokens de actualización, los códigos de autorización, los códigos de dispositivo y los enlaces ya enviados dejan de funcionar. `/connect/authorize`, la aprobación de dispositivo, dar un consentimiento, responder a una solicitud de aprobación y cambiar segundos factores rechazan de inmediato una sesión anterior. En los demás sitios dura hasta su siguiente comprobación del sello de seguridad (`Auth:SecurityStampRevalidationMinutes`, 30 por defecto), y hasta entonces todavía puede leer la sesión y la lista de aplicaciones (`GET /api/auth/session`, `GET /api/auth/apps`), leer y cambiar el perfil, listar y revocar consentimientos y grants, listar solicitudes de aprobación, consultar y denegar un código de dispositivo, cerrar la sesión y, con [sesiones del lado del servidor](auth-api#sessions-self-service), listar las sesiones de la cuenta y terminarlas, incluidas las abiertas desde el cambio, junto con sus tokens de actualización.
- `/connect/userinfo` rechaza un token de acceso anterior con `401`, un intercambio de tokens rechaza uno como su `subject_token` con `invalid_grant`, y la [introspección](auth-api#token-introspection-rfc-7662) responde `active: false`. Como `actor_token`, del que solo se comprueba que sea un token válido del cliente que llama, un token anterior se acepta y no cambia nada en el resultado. Una API que comprueba los tokens de acceso por sí misma acepta uno hasta que caduque.
- La introspección responde `active: false` para todos los tokens de la cuenta hasta que se demuestre la dirección, incluido uno que un administrador haya emitido desde el cambio.
- La demostración no devuelve nada. Un token de acceso o de actualización anterior a ella sigue rechazado, y también lo que se canjea a partir de un inicio de sesión o una aprobación de dispositivo que estaba en curso cuando cambió la dirección.
- A la contraseña correcta, o a una passkey, se responde `403 address_changed`. A una contraseña incorrecta se responde como antes.
- Un inicio de sesión de empresa que la cuenta ya tiene, cuando no demuestra la dirección, se devuelve con [`error=address_changed`](auth-api#sign-in-rule-refusals).
- Cuando un restablecimiento de contraseña [no es una vía de entrada](#how-the-person-gets-back-in), un inicio de sesión de empresa dice en su lugar `address_changed_contact_admin`, y también una passkey bajo una regla de inicio de sesión que excluye la contraseña y todavía permite passkeys. A una contraseña ahí, y a una passkey en un dominio encaminado o bajo una regla que excluye las passkeys, se responde como a cualquier cuenta; bajo una regla que solo permite un inicio de sesión de empresa, eso es `403 sign_in_method_not_allowed`. La aplicación de inicio de sesión muestra el nuevo código sin enlace de restablecimiento.
- `EmailConfirmed` y `email_verified` no dicen si la dirección está demostrada. Un cambio hecho por un token con alcance de cliente los deja como estaban. El directorio de una organización confirma la nueva dirección solo cuando está en el dominio verificado de la organización y esa reclamación no ha [caducado](organizations#re-checking-a-verified-domain).

### Cómo vuelve a entrar la persona {#how-the-person-gets-back-in}

Un inicio de sesión de empresa que la cuenta ya tiene, y la confirmación de un administrador, conservan los métodos de inicio de sesión de la cuenta y revocan sus grants una vez más, conservando los enlaces de contraseña enviados a la nueva dirección.

**Con un inicio de sesión de empresa que la cuenta ya tiene.** Un inicio de sesión a través de él abre la cuenta, que conserva su contraseña, sus passkeys, sus segundos factores y sus inicios de sesión de empresa. El proveedor tiene que enviar la nueva dirección y no debe decir `email_verified: false`. El dominio no debe estar encaminado a otra conexión. Y la conexión tiene que ser una que podría [adoptar la cuenta](self-service-sso#domains-an-organization-has-verified) por esa dirección, o una de confianza para ella: pertenece a la organización que verificó el dominio, con una reclamación que no ha caducado, o no pertenece a ninguna organización y, o bien incluye el dominio en `AllowedDomains`, o bien ninguna organización lo ha verificado. Cuando el proveedor identifica a las personas por su dirección, la dirección antigua se queda en la cuenta como inicio de sesión también después de esto: [elimínelo](#what-an-administrator-can-do) antes de que esa dirección pase a otra persona.

En una conexión sin organización y sin `AllowedDomains`, en un dominio que ninguna organización ha verificado, esa demostración es solo la palabra del proveedor, también cuando el proveedor no dice si la dirección está verificada. Cuando un proveedor deja que las personas editen su propia dirección, dé a la conexión `AllowedDomains`, que rechaza cualquier otro dominio, o verifique el dominio, lo que impide que una conexión demuestre una dirección en él salvo que pertenezca a esa organización o incluya el dominio. Ninguna de las dos cosas impide que una persona elija la dirección de un compañero en un dominio para el que la conexión es de confianza, así que el proveedor tiene que ser uno en el que solo un administrador pueda cambiar la dirección.

**Con un restablecimiento de contraseña.** [Contraseña olvidada](auth-api#forgot-password) envía un enlace a la nueva dirección, también para una cuenta sin contraseña. Un restablecimiento no es una vía de entrada cuando el dominio de la nueva dirección está encaminado a una conexión, o una [regla de inicio de sesión](organizations#sign-in-rules) excluye la contraseña: ahí no se puede iniciar sesión con contraseña, y no se envía nada. El restablecimiento elimina primero la contraseña anterior, los segundos factores, las passkeys y los inicios de sesión de empresa, así que la persona los vuelve a configurar.

**Como alguien nuevo.** Un restablecimiento de contraseña, un primer inicio de sesión con un inicio de sesión de empresa que la cuenta no tenía y una cuenta [reclamada al registrarse](user-upgrade) cuentan todos como alguien nuevo: lo que la cuenta tenía antes se elimina y entonces se abre. Cuando un restablecimiento no es una vía de entrada, la cuenta tampoco se puede reclamar registrándose. Un proveedor que identifica a una persona por su dirección (un NameID `emailAddress` de SAML, o un `sub` que es la dirección) envía un inicio de sesión nuevo después de un cambio de dirección, así que esto es lo que obtiene su gente. Cuando la conexión no puede adoptar la cuenta, ese inicio de sesión se rechaza con `access_denied`.

Un inicio de sesión de empresa no deja entrar a la persona cuando:

- el proveedor envía una dirección distinta de la de la cuenta: todavía la antigua, o un alias que envía siempre. Confirme la dirección como administrador, antes de cualquier restablecimiento de contraseña, que eliminaría también el inicio de sesión de empresa. En un dominio encaminado, la confirmación es entonces la única forma de volver a entrar. La confirmación no ayuda cuando ese inicio de sesión de empresa no está en la cuenta: la persona nunca lo usó, o lo eliminó un administrador, un restablecimiento de contraseña o una invitación reenviada. Si la conexión crea cuentas (`JitProvisioningEnabled`), su inicio de sesión crea entonces una segunda cuenta vacía. Los inicios de sesión posteriores con el mismo identificador abren también esa segunda cuenta, incluso cuando envían la nueva dirección. Si la conexión no crea cuentas, el inicio de sesión se rechaza con `access_denied`. Para que el inicio de sesión abra la primera cuenta, vincúlelo a esa cuenta (`POST /api/v1/profile/{userId}/identities`): véase **Fusionar una segunda cuenta** más abajo.
- el `AllowedDomains` de la conexión no incluye el nuevo dominio. El inicio de sesión se rechaza con `access_denied` hasta que lo incluya, y confirmar la dirección no cambia eso.
- la persona también pertenece a otra organización, y la organización de la conexión no ha verificado el nuevo dominio o esa reclamación ha caducado. Confirme la dirección, o deje que la persona restablezca su contraseña cuando el restablecimiento sea una vía de entrada.
- el proveedor identifica a la persona por su dirección y la conexión no puede adoptar la cuenta. El nuevo identificador es un inicio de sesión nuevo, así que confirmar por sí solo no sirve, y después de la confirmación a una cuenta sin contraseña tampoco se le envía ningún restablecimiento. Restablezca primero la contraseña, cuando eso sea una vía de entrada, o [vincule el nuevo identificador](admin-api#link-external-identity) (`POST /api/v1/profile/{userId}/identities`).

### Lo que puede hacer un administrador {#what-an-administrator-can-do}

**Confirmar la dirección**, cuando la cuenta sigue siendo de la misma persona. Envíe `PUT /api/v1/profile` con `emailConfirmed: true` y la nueva dirección de la cuenta como `email`, también cuando la cuenta ya figura como confirmada. Sin `email`, o con otra dirección, la respuesta es `409 confirmed_email_required` y no cambia nada, así que un formulario que devuelve `emailConfirmed: true` en cada guardado no confirma una dirección que nadie ha mirado. `POST /api/v1/profile/confirm-email` hace lo mismo con el token de un correo de verificación.

Cuando el proveedor identifica a las personas por su dirección, la dirección antigua se queda en la cuenta como inicio de sesión. Antes de que esa dirección pase a otra persona, [elimine ese inicio de sesión](admin-api#unlink-external-identity) (`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`); si no, el inicio de sesión de empresa de esa persona abre esta cuenta.

**[Reenviar la invitación](admin-api#resend-invite)** para empezar la cuenta de cero: lo que tenía se elimina y se envía un enlace a la nueva dirección. Cuando un restablecimiento [no es una vía de entrada](#how-the-person-gets-back-in), se rechaza con `409 address_confirmation_required` y no se elimina nada: el enlace establecería una contraseña que no sirve para iniciar sesión en ningún sitio. Confirme la dirección en su lugar.

**Fusionar una segunda cuenta**, cuando un inicio de sesión de empresa ha creado otra para la misma persona: [vincule el identificador](admin-api#link-external-identity) a la primera cuenta (`POST /api/v1/profile/{userId}/identities`, con el `provider` y el `providerKey` que la segunda cuenta muestra en `externalLogins`), y confirme la dirección de la primera cuenta cuando siga pendiente. El inicio de sesión de empresa abre entonces la primera cuenta, y la segunda se puede [eliminar](admin-api#delete-user).

Una contraseña puesta por un administrador no demuestra la dirección. Tampoco que la persona siga el enlace que un administrador envía con [`send-verification-email`](admin-api#send-verification-email), que solo va a una dirección sin confirmar.

### Antes de que una empresa pase a un dominio nuevo {#before-a-company-moves-to-a-new-domain}

Configure primero el nuevo dominio en su conexión. Añádalo a `AllowedDomains`, cuando la conexión los tiene, y en el caso de una organización [verifíquelo](organizations#domain-verification). Cambie después las direcciones en el directorio. Una conexión que tiene `AllowedDomains` sin el nuevo dominio rechaza a todos los que están en él.

### Una persona nueva necesita una entrada nueva {#a-new-person-needs-a-new-entry}

Cuando una cuenta vaya a pasar a otra persona, no cambie el nombre de la entrada del directorio. Añada una entrada nueva para la persona nueva y elimine la antigua. Una entrada renombrada puede conservar el identificador con el que el proveedor inicia sesión (el `sub` de OIDC, o un NameID persistente de SAML). Se toma entonces por el nuevo nombre de una misma persona: el primer inicio de sesión de empresa de la persona nueva abre la cuenta, en la que siguen la contraseña, las passkeys y los segundos factores de la persona anterior.

### Qué se guarda {#what-is-stored}

Mientras la dirección está sin demostrar, la cuenta lleva el atributo personalizado `authagonal:server_record_no_registration_can_write:address_moved_not_proven`. Un host con su propio `IUserStore` tiene que persistir `CustomAttributes`. Cuando los demás atributos personalizados de la cuenta no le dejan sitio, el cambio de dirección se rechaza con un `400 invalidValue` de SCIM y no se escribe nada. Una solicitud que desactiva a la persona no se rechaza por esto: la dirección se queda y el resto se aplica. La solicitud de un token con alcance de cliente se aplica del mismo modo cuando la persona ya estaba inactiva y sigue estándolo.

## Limitaciones conocidas {#known-limitations}

- **Tamaño de grupo:** un grupo está limitado a `Auth:MaxScimGroupMembers` (10.000 por defecto), y el proveedor de almacenamiento tiene además su propio límite, porque un grupo es un único elemento almacenado: 1 MiB en Azure Table Storage, que admite los 10.000 por defecto, y 400 KB en DynamoDB, unos 10.500 miembros con identificadores de 36 caracteres. Un grupo que el proveedor no puede contener se rechaza con `400` `invalidValue` y se deja como estaba.
- **Sin operaciones masivas:** los usuarios y grupos deben aprovisionarse de uno en uno.
- **Sin ordenación:** los listados de usuarios devuelven el orden del almacenamiento con la paginación por cursor; los listados de grupos se ordenan por fecha de creación.
- **Sin gestión de contraseñas:** los usuarios aprovisionados por SCIM solo se autentican mediante SSO.
- **Tombstone, no borrado:** `DELETE` desactiva el recurso y lo marca con un tombstone (un `GET` posterior devuelve 404, según RFC 7644 §3.6) en lugar de eliminar permanentemente el registro local del usuario. Para el borrado, use la API de administración.
- **Ids de cliente:** no haga que un id de cliente empiece por `organization:`. Los grupos de las organizaciones se guardan bajo ese prefijo.
- **Creaciones simultáneas:** dos `POST` en el mismo instante pueden dar a dos miembros de una organización el mismo `externalId`.
- **Un `externalId` ocupado durante una creación:** un `POST` a `/scim/v2/Users` cuyo `externalId` toma otra cuenta mientras se escribe responde `500` y deja la cuenta creada sin el índice de `externalId` y sin aprovisionar en las aplicaciones. Un `POST` repetido responde `409` por su `userName`.
- **Un cambio rechazado dos veces:** un `PUT` o `PATCH` que pierde un `externalId` frente a otra cuenta, y no puede restaurar la suya, porque se escribió de nuevo entretanto o porque la dirección que tenía ya está ocupada, responde `500` con el cambio aún aplicado, incluido el `externalId` en la cuenta, mientras el índice sigue señalando a la otra cuenta. No se ejecuta nada de lo que sigue a la escritura: un cambio que desactivó la cuenta deja sus concesiones hasta que se envía de nuevo la solicitud, que responde `200`, las revoca y ejecuta los `IAuthHook`. El índice sigue señalando a la otra cuenta.

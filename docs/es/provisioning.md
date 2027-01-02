---
layout: default
title: Aprovisionamiento
locale: es
---

# Aprovisionamiento TCC

Authagonal aprovisiona usuarios en las aplicaciones descendentes mediante el patrón **Try-Confirm-Cancel (TCC)**. Esto garantiza que todas las aplicaciones estén de acuerdo antes de que un usuario obtenga acceso, con una reversión limpia si alguna aplicación lo rechaza.

## Cuándo se ejecuta el aprovisionamiento {#when-provisioning-runs}

El aprovisionamiento se ejecuta automáticamente cada vez que se crea un usuario, sea cual sea la vía de creación, salvo que un usuario invitado no se aprovisiona al invitarlo, sino en su primera autorización a través de un cliente con `ProvisioningApps`:

| Endpoint | Desencadenante |
|---|---|
| `POST /api/v1/profile/` | Creación de un usuario por un administrador |
| `POST /api/auth/register` | Registro de autoservicio |
| SAML ACS (`POST /saml/{id}/acs`) | Primer inicio de sesión SSO (usuario nuevo) |
| Callback de OIDC (`GET /oidc/callback`) | Primer inicio de sesión SSO (usuario nuevo) |
| SCIM (`POST /scim/v2/Users`) | Aprovisionamiento desde el proveedor de identidad |
| `GET /connect/authorize` | Primera autorización a través de un cliente con `ProvisioningApps` |

Las combinaciones de aplicación y usuario ya aprovisionadas se omiten (se registran en la tabla `UserProvisions`). Una [admisión en una organización](#organization-admission) mediante SCIM vuelve a preguntar a todas las aplicaciones, y un `POST` con alcance de organización y `active: false` crea la cuenta sin preguntar a ninguna.

Las vías de creación de usuarios aprovisionan en **todas las aplicaciones configuradas**. El endpoint de autorización aprovisiona solo en la lista `ProvisioningApps` del cliente.

**En caso de rechazo:** si alguna aplicación de aprovisionamiento rechaza al usuario en la fase Try, falla un callback o la transacción falla después de los Confirm, se cancela o se compensa a toda aplicación que pueda conservar algo del usuario (consulte [Fallo y compensación](#failure-and-compensation)) y el usuario recién creado se revierte con una única reversión que comparten las vías que crean usuarios (consulte [Reversión de un usuario creado](#rollback-of-a-created-user)). El usuario queda en Authagonal y en todas las aplicaciones aprovisionadas, o en ninguna. Así se evitan usuarios creados a medias. Lo que ve quien llama depende de la vía:

| Vía | Respuesta |
|---|---|
| Creación por un administrador (`POST /api/v1/profile/`), registro de autoservicio | `422 Unprocessable Entity` con el motivo del rechazo |
| SAML ACS, callback de OIDC | `400 Bad Request`, `{ "error": "provisioning_rejected", "message": "..." }` |
| Creación por SCIM, con alcance de cliente | `400` de SCIM, `scimType: invalidValue`, con un mensaje fijo (el texto de la aplicación descendente no se devuelve al proveedor de identidad) |
| SCIM, con alcance de organización | Consulte [Admisión en una organización](#organization-admission) |
| Confirmación de la toma de posesión de una cuenta sin contraseña | `400 provisioning_rejected` en JSON, o una redirección a `/login?error=provisioning_rejected&error_description=...` para un clic en el navegador (consulte [Actualizar un usuario](user-upgrade)) |
| `GET /connect/authorize` | Redirección de vuelta al cliente con `error=access_denied` |

La solicitud de creación por un administrador acepta `skipProvisioning: true`, para quien llama siendo una parte propia que es en sí misma el destino del aprovisionamiento y no quiere que se vuelva a entrar en su propio callback mientras está a mitad de configurar al usuario. Para ese usuario no se aprovisiona nada ni se llama a ninguna aplicación.

## Configuración {#configuration}

### 1. Definir las aplicaciones de aprovisionamiento
{: id="1-define-provisioning-apps"}

En `appsettings.json`:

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

`ReceiveGroups` es opcional (`false` por defecto): la aplicación recibe además [callbacks de grupos](#group-callbacks).

`TryTimeoutSeconds` es opcional (60 por defecto). Se aplica por completo al Try de alguien a quien SCIM añade a una organización o vuelve a admitir en ella, y a `/groups/try`; cualquier otro Try (registro, inicio de sesión, creación por un administrador) se abandona a los 10 segundos como máximo, sea cual sea el valor. Auméntelo cuando la aplicación descendente realice trabajo real durante esos dos. Confirm, Cancel y Deprovision usan siempre un tiempo de espera fijo y corto (10 segundos) que no se puede ajustar; siempre deberían ser operaciones ligeras. Un valor de cero o menos puesto en la configuración impide que el host arranque, y el mensaje nombra el ajuste.

La sección de configuración `ProvisioningApps` solo se lee cuando no hay ningún `IProvisioningAppStore` registrado. Los proveedores de Azure Table, AWS y SQL registran uno cada uno, y entonces la biblioteca resuelve las aplicaciones desde el almacén (consulte [Resolución personalizada de aplicaciones](#custom-app-resolution)), así que con un proveedor persistente defina las aplicaciones mediante la API de administración en lugar de en `appsettings.json`.

### 2. Asignar aplicaciones a clientes
{: id="2-assign-apps-to-clients"}

Cada cliente declara en qué aplicaciones deben aprovisionarse sus usuarios mediante el campo `provisioningApps` del registro del cliente. Establézcalo a través de la API de administración de clientes (la sección de configuración `Clients` no incluye este campo). Al crear un cliente se vincula el registro completo, y `PUT /api/v1/clients/{clientId}` fusiona los campos que envíe con el cliente almacenado, así que una solicitud que solo lleve `provisioningApps` deja el resto del cliente sin cambios:

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

Cuando un usuario se autoriza a través de `web-app`, se le aprovisiona en `my-backend` si todavía no lo estaba.

## Protocolo TCC {#tcc-protocol}

Authagonal hace tres tipos de llamadas HTTP a su endpoint de aprovisionamiento. Todas usan `POST` con cuerpos JSON y `Authorization: Bearer {ApiKey}`.

### Fase 1: Try {#phase-1-try}

**Solicitud:** `POST {CallbackUrl}/try`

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

Los campos nulos (incluido `customAttributes` cuando el usuario no tiene ninguno) se omiten de la carga. `organizationId` es la propia de la cuenta y se omite mientras la persona esté suspendida en esa organización o haya sido eliminada de ella.

**Respuestas esperadas:**

| Estado | Cuerpo | Significado |
|---|---|---|
| `200` | `{ "approved": true }` | El usuario se puede aprovisionar. La aplicación crea un registro **pendiente**. |
| `200` | `{ "approved": false, "reason": "..." }` | El usuario se rechaza. No se crea ningún registro. |
| `2xx` | Cuerpo vacío | Se trata como aprobado. |
| `2xx` | Cuerpo no interpretable | Se trata como aprobado, salvo en una [admisión en una organización](#organization-admission). |
| Distinto de 2xx | Cualquiera | Se trata como fallo. |

Devuelva un valor `approved` explícito. Una respuesta cuyo cuerpo no se puede leer como JSON se aprueba, así que un endpoint mal configurado que responde `200` con una página HTML aprueba a todos los usuarios. Una [admisión en una organización](#organization-admission) es la excepción: ahí es un fallo.

El `transactionId` identifica este intento de aprovisionamiento. Su aplicación debería guardarlo junto al registro pendiente.

Una respuesta de aprobación también puede devolver `organizationId`, `customAttributes` y `emailVerified`. Authagonal los fusiona en el usuario: `organizationId` solo se aplica si el usuario todavía no tiene uno (las aplicaciones posteriores de la misma transacción ven la asignación anterior), las entradas de `customAttributes` se fusionan clave por clave, y `emailVerified: true` marca como confirmado el correo del usuario (úselo cuando la aplicación descendente ya haya verificado la dirección; el registro de autoservicio omite entonces el correo de verificación). Tanto `organizationId` como los atributos pasan a los tokens (claim `org_id`; los atributos personalizados, mediante la configuración `UserClaims` del ámbito). Los valores fusionados se guardan en el usuario una vez que todas las aplicaciones han confirmado. En una [admisión en una organización](#organization-admission), `organizationId` se ignora.

También puede devolver `alreadyExists: true` (un booleano, `false` si falta) para indicar que la aplicación ya tenía a este usuario antes de esta transacción, como ocurre con uno traído por una migración, que no tiene registro de aprovisionamiento. Consulte [Aplicaciones que el usuario ya tenía](#apps-the-user-already-had).

### Fase 2: Confirm {#phase-2-confirm}

Solo se llama si **todas** las aplicaciones devolvieron `approved: true` en la fase Try.

**Solicitud:** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Respuesta esperada:** `2xx` (con cualquier cuerpo). Su aplicación promueve el registro pendiente a confirmado. Una respuesta distinta de 2xx o un tiempo de espera agotado (10 segundos) cuenta como un Confirm fallido. Solo se lee el estado, así que el tamaño del cuerpo no importa. Una respuesta correcta significa que su aplicación tiene ahora la cuenta del usuario, sea cual sea lo que respondió a `/try`: consulte [Aplicaciones que el usuario ya tenía](#apps-the-user-already-had).

### Fase 3: Cancel {#phase-3-cancel}

Se llama cuando la transacción falla, para limpiar lo que dejó:

- Si el Try de **alguna** aplicación se rechazó, falló (una respuesta de más de 1 MiB cuenta como fallo) o agotó el tiempo de espera, **se envía Cancel a todas las aplicaciones que ya recibieron Try**: las aplicaciones cuyo Try tuvo éxito y también la aplicación cuyo Try falló, porque puede haber hecho trabajo antes de que el rechazo o el fallo llegara a Authagonal (un Try que agotó el tiempo de espera, en particular, puede haber terminado en el lado de la aplicación).
- Si el Confirm de una aplicación falla, se envía Cancel a la aplicación que falló y a todas las que aún no se han confirmado (consulte [En caso de fallo parcial de Confirm](#on-partial-confirm-failure)).

Como también se cancela la aplicación que falló, un Cancel puede llegar a una aplicación que no tiene ningún registro para el `transactionId`; respóndalo igualmente con `2xx`. A una aplicación que ya tenía al usuario se le puede enviar un Cancel después de su Confirm (consulte [Aplicaciones que el usuario ya tenía](#apps-the-user-already-had)).

**Solicitud:** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Respuesta esperada:** `200` (con cualquier cuerpo). Su aplicación elimina el registro pendiente.

Un Cancel que falla se envía una vez más de inmediato, y si también falla, Authagonal registra el error y continúa: un Cancel nunca se reintenta después de eso, porque lo cubre la caducidad propia que su aplicación aplica a los registros no confirmados. Como red de seguridad, su aplicación debería **eliminar los registros no confirmados tras un TTL** (p. ej., 1 hora).

## Diagrama de flujo {#flow-diagram}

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

### En caso de fallo {#on-failure}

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

### En caso de fallo parcial de Confirm {#on-partial-confirm-failure}

Si un Confirm falla, Authagonal revierte toda la transacción:

1. La aplicación que falló y todas las que aún no se han confirmado reciben `POST {CallbackUrl}/cancel`.
2. La aplicación que falló y después todas las que ya confirmaron **en esta transacción** (la más reciente primero) se compensan con `DELETE {CallbackUrl}/users/{userId}` (la misma llamada que el [desaprovisionamiento](#deprovisioning)). También se envía el DELETE a la aplicación que falló porque su Confirm puede haberse aplicado antes de que el fallo llegara a Authagonal (un tiempo de espera agotado, una conexión cortada al enviar la respuesta), y Cancel no hace nada con una aplicación que ya pasó su Confirm. Las aplicaciones en las que el usuario se aprovisionó en una transacción anterior no se tocan (consulte [Aplicaciones que el usuario ya tenía](#apps-the-user-already-had)).
3. Se genera un error de aprovisionamiento, y la vía que hizo la llamada revierte al usuario recién creado (o, en el caso del endpoint de autorización, responde con un error).

No se escribe ningún registro de aprovisionamiento para una transacción cuyo Confirm falló, así que un reintento vuelve a intentarlo con todas las aplicaciones.

La misma compensación se ejecuta cuando algo falla después de los Confirm: al escribir los registros de aprovisionamiento o al guardar en el usuario los valores que fusionaron las aplicaciones (`organizationId`, `customAttributes`, `emailVerified`). Se envía el `DELETE` a todas las aplicaciones confirmadas en esta transacción, y se eliminan los registros de aprovisionamiento que escribió la transacción.

## Fallo y compensación {#failure-and-compensation}

| Dónde falla | Qué hace Authagonal |
|---|---|
| Antes del primer Try (no se puede leer la lista de aplicaciones o los registros de aprovisionamiento del usuario, o una aplicación no tiene configuración) | No se ha llamado a nada, así que no se cancela nada. Se genera un error de aprovisionamiento y quien llama revierte. |
| Un Try se rechaza, falla o agota el tiempo de espera | Se envía `/cancel` a todas las aplicaciones que ya recibieron Try, incluida la que falló. |
| Un Confirm falla | Se envía `/cancel` a la aplicación que falló y a todas las no confirmadas; se envía `DELETE` a la aplicación que falló y a todas las confirmadas antes que ella. |
| Falla la escritura de los registros de aprovisionamiento o el guardado de la fusión | Se envía `DELETE` a todas las aplicaciones confirmadas en esta transacción. |
| Un `DELETE` de compensación no se realiza | Se envía una vez más de inmediato; si tampoco se realiza, queda **adeudado** (más abajo). |

Todo fallo dentro del aprovisionamiento, incluida una lectura del almacén antes del primer Try, llega a quien llama como un error de aprovisionamiento, de modo que se ejecuta la reversión de quien llama. La compensación se ejecuta aunque la solicitud que la inició se haya abandonado: que el cliente cuelgue no puede dejar una cuenta huérfana en una aplicación.

### DELETE de compensación y eliminaciones adeudadas {#compensating-deletes-and-owed-deletes}

Un `DELETE {CallbackUrl}/users/{userId}` de compensación está **realizado** cuando la aplicación responde `2xx` o `404` (no conserva ninguna cuenta de ese usuario, que es para lo que servía el DELETE). Cualquier otra respuesta, o la ausencia de respuesta, no cuenta como realizado.

Un `DELETE` que no se realiza se envía de nuevo de inmediato. Si también falla, se registra como **adeudado**: un registro por usuario y aplicación, en una tabla propia (`OwedCompensations` en Azure Table Storage, DynamoDB y SQL por igual) que nunca se lee como registro de aprovisionamiento, de modo que una eliminación adeudada nunca se confunde con que el usuario esté aprovisionado en esa aplicación. El registro lleva el id de la transacción, cuándo pasó a estar adeudado el DELETE, el número de reintentos y lo último que respondió la aplicación.

El reintentador de compensaciones adeudadas envía entonces el `DELETE` de nuevo hasta que la aplicación responde `2xx` o `404`, y elimina el registro. Este reintentador:

- lo envía por primera vez un minuto después de que pasara a estar adeudado y espera el doble tras cada intento fallido, hasta una hora; se mantiene en una hora y **nunca se rinde**, y registra cada intento y lo que respondió la aplicación;
- se ejecuta solo en el líder del clúster (un nodo independiente es siempre el líder) y lee la tabla de eliminaciones adeudadas cada cinco minutos cuando no hay nada que venza antes;
- sigue reintentando con una aplicación que ya no está configurada, porque la eliminación sigue adeudada, mientras el host tenga al menos una aplicación configurada;
- descarta sin enviar una eliminación adeudada cuando el usuario se ha vuelto a aprovisionar desde entonces en esa aplicación (un registro de aprovisionamiento más reciente que el adeudo), porque enviarla eliminaría la cuenta que creó la transacción posterior;
- `AddAuthagonal` lo registra. Un host que se compone con `AddAuthagonalCore` y registra sus propios almacenes lo registra con `AddHostedService<OwedCompensationRetrier>()`; un host que no registra ningún `IOwedCompensationStore` no puede dejar nada adeudado: el reintentador se detiene de inmediato, y un DELETE compensatorio que falla dos veces solo se registra en el log como Error y se descarta, de modo que la cuenta de la app queda atrás y hay que eliminarla a mano. Un host así debería registrar un `IOwedCompensationStore`.

Un host sin ninguna aplicación de aprovisionamiento configurada nunca lee la tabla `OwedCompensations` y no ve nada de esto. Las eliminaciones que sigan adeudadas de cuando tenía una permanecen almacenadas y se vuelven a procesar en cuanto se configura una aplicación. `OwedCompensations` está entre las tablas de la [copia de seguridad](backup-restore#default-tables) por defecto.

### Aplicaciones que el usuario ya tenía {#apps-the-user-already-had}

Un reaprovisionamiento forzado (`ReprovisionAsync`) vuelve a ejecutar todas las aplicaciones aunque el usuario ya tenga un registro de aprovisionamiento. La compensación nunca envía `DELETE` a una aplicación así, solo `/cancel`: un reaprovisionamiento fallido no debe quitar una cuenta de aplicación que el usuario tiene hoy. Por eso `/cancel` también debe deshacer el `/confirm` de esa transacción. Lo mismo ocurre cuando otra transacción registró al usuario en la aplicación mientras esta se ejecutaba (la misma solicitud enviada dos veces): la aplicación recibe `/cancel` y el registro se conserva.

Por lo demás, Authagonal solo conoce una cuenta por su registro de aprovisionamiento. Una aplicación que tenía al usuario sin él, por ejemplo una cuyas personas se trajeron con la [herramienta de migración](migration), lo indica respondiendo a `/try` con `alreadyExists: true`. En esa transacción la aplicación se trata como una que el usuario ya tenía: recibe `/cancel` y nunca `DELETE`, ni en el momento ni como borrado pendiente. El registro de aprovisionamiento se sigue escribiendo cuando la transacción tiene éxito y se elimina cuando falla.

Una aplicación así sigue debiendo la cuenta en `/confirm`. Una respuesta correcta a `/confirm` significa que la aplicación tiene ahora la cuenta del usuario, sea cual sea lo que respondió a `/try`: entre ambas llamadas, otro inicio de sesión de la misma persona puede haber fallado y hecho que se borrara la cuenta. Una aplicación que descubre que ya no está la vuelve a crear, o responde a `/confirm` con un error, que hace fallar la transacción, de modo que el siguiente inicio de sesión vuelve a preguntar.

### Reversión de un usuario creado {#rollback-of-a-created-user}

Las vías que crean un usuario y después lo aprovisionan se revierten mediante **una única reversión compartida** cuando falla el aprovisionamiento:

| Quien llama | Respuesta |
|---|---|
| Registro de autoservicio (`POST /api/auth/register`) | `422`, `provisioning_rejected` |
| Creación por un administrador (`POST /api/v1/profile/`) | `422`, `provisioning_rejected` |
| SAML ACS | `400`, `provisioning_rejected` |
| Callback de OIDC | `400`, `provisioning_rejected` |
| Creación por SCIM (`POST /scim/v2/Users`), con alcance de cliente | SCIM `400`, `scimType: invalidValue` |
| SCIM, con alcance de organización | Consulte [Admisión en una organización](#organization-admission) |

La reversión elimina todo lo que la creación hizo para ese usuario, en este orden: los registros de aprovisionamiento del usuario, la entrada del índice de id externo de SCIM que estableció la creación (solo una creación por SCIM establece una) y el usuario. Una solicitud enviada de nuevo después no encuentra nada de la primera y tiene éxito. Cada eliminación se ejecuta por separado, nunca con el token de cancelación de la solicitud, de modo que un cliente que cuelga no puede dejar al usuario a medio eliminar. Que falle una eliminación no detiene las demás; cuando se han intentado todas, los fallos se lanzan juntos, de modo que quien llama nunca informa de una reversión que no ocurrió (en ese caso no se envía la respuesta de la tabla). Las eliminaciones adeudadas no forman parte de la reversión: describen eliminaciones aún por hacer en aplicaciones descendentes y sobreviven al usuario.

Cada vía mantiene su propia respuesta, como en la tabla; solo la eliminación es compartida.

## Admisión en una organización {#organization-admission}

Cuando el [directorio](scim#organization-scoped-scim) de una organización convierte a alguien en un miembro `active`, o abre su cuenta cerrada, antes se pregunta a todas las aplicaciones de aprovisionamiento. Los cambios de nombre, roles o grupos, la desactivación y `DELETE` no preguntan.

Es una transacción como cualquier otra, con estas diferencias:

- Se pregunta a todas las aplicaciones configuradas, también a una que ya tiene a la persona.
- `organizationId` en `/try` es la organización a la que se está incorporando, sea cual sea la de la propia cuenta.
- **Apruebe un `/try` para alguien que ya cuenta en esa organización, sin ocupar una segunda plaza.**
- **`/cancel` debe deshacer el `/confirm` de esa transacción además de su `/try`.** A una aplicación que ya tenía a la persona nunca se le envía `DELETE` (consulte [Aplicaciones que el usuario ya tenía](#apps-the-user-already-had)).
- Una respuesta `2xx` con un cuerpo que no se puede leer es un fallo, no una aprobación. Un cuerpo vacío aprueba.
- `organizationId` en la respuesta se ignora. `customAttributes` y `emailVerified` se fusionan, y se retiran de nuevo si la admisión falla.
- La pertenencia se escribe después de que todas las aplicaciones hayan confirmado. Si esa escritura falla, las aplicaciones se compensan igual que ante un Confirm fallido.

| Resultado | Respuesta SCIM |
|---|---|
| Una aplicación responde `"approved": false` | `400 invalidValue`, con el `reason` de la aplicación |
| Cualquier otro fallo | `503`; la solicitud se puede volver a enviar |

En ambos casos no se deja entrar a nadie, y se elimina la cuenta que se hubiera creado para la solicitud.

**Su propio orquestador.** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` tiene una implementación por defecto que ejecuta `ReprovisionAsync` y después `commit`. Una implementación existente sigue compilando, pero a sus aplicaciones no se les indica la organización y conservan su plaza cuando `commit` falla. Sobrescríbalo si una aplicación cuenta plazas. Ejecute `commit` solo después de que todas las aplicaciones hayan aceptado. Para un `400` con el motivo de la aplicación, lance una `ProvisioningException` con `Refused = true`; cualquier otro fallo es un `503`.

## Callbacks de grupos {#group-callbacks}

A una aplicación con `ReceiveGroups` se le pregunta por cada cambio que un directorio hace en los [grupos SCIM](scim#groups) de una organización, y puede rechazarlo. Los grupos de los tokens con alcance de cliente no se envían. Las llamadas son `POST {CallbackUrl}/groups/try` y después `/groups/confirm` o `/groups/cancel`, con `Authorization: Bearer {ApiKey}`.

Una herramienta de diseño que da a cada miembro de `Design team` una plaza en un conjunto de licencias recibe esto en `/groups/try`:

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

`change` es `upsert` o `delete`. `externalId` se omite cuando el grupo no tiene ninguno. Una eliminación lista los miembros del grupo en `removeMembers`. `/groups/confirm` tiene el mismo cuerpo, con los miembros tal como se escribieron. `/groups/cancel` tiene:

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

Respuestas a `/groups/try`:

| Status | Cuerpo | Significado |
|---|---|---|
| `2xx` | Vacío, o `{ "approved": true }` | Aceptado. |
| `2xx` | `{ "approved": false, "reason": "..." }` | El cambio se rechaza. |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | Aceptado, salvo para estas personas. |
| `2xx` | Un cuerpo que no se puede leer | Fallo. |
| Distinto de 2xx | Cualquiera | Fallo. |

- El orden es: el `/groups/try` de todas las aplicaciones, después se escribe el grupo y después el `/groups/confirm` de todas las aplicaciones.
- Un rechazo es un `400 invalidValue` para el directorio, con el `reason`. A las aplicaciones que habían aceptado se les envía `/groups/cancel`.
- `refusedMembers` solo cuenta para las personas de `addMembers` o `removeMembers`. En `PATCH` se hace el resto del cambio y la respuesta es entonces `400`. En `POST`, `PUT` y `DELETE` se rechaza el cambio completo.
- Ante un fallo, el grupo se queda como estaba y la respuesta es `503`; el directorio vuelve a enviar la solicitud. `/groups/cancel` debe deshacer el `/groups/try` o el `/groups/confirm` de esa transacción.
- Si el grupo cambia mientras se pregunta a las aplicaciones, de modo que el cambio va más allá de lo que aprobaron, se les vuelve a preguntar con un `transactionId` nuevo. Tras tres rondas, la respuesta es `503`.
- `/groups/try` espera `TryTimeoutSeconds`; Confirm y Cancel esperan 10 segundos. Un Cancel fallido se envía una vez más, así que haga caducar usted mismo los registros sin confirmar.

A una persona que abandona la organización o queda suspendida no se la envía aquí. Los [eventos de organización](organizations#organization-events) `organization.member.removed` y `organization.member.suspended` son el único aviso.

## Resolución personalizada de aplicaciones {#custom-app-resolution}

La biblioteca elige por usted el origen de las aplicaciones:

- Cuando hay un `IProvisioningAppStore` registrado, cosa que hacen todos los proveedores de Azure Table, AWS y SQL, las aplicaciones proceden del almacén (`StoreProvisioningAppProvider`) y se gestionan mediante la API de administración que se describe más abajo.
- En caso contrario, se leen de la sección de configuración `ProvisioningApps` (`ConfigProvisioningAppProvider`).

Registre su propio `IProvisioningAppProvider` antes de `AddAuthagonal` para resolver las aplicaciones de otra manera, por ejemplo por inquilino; el valor por defecto de la biblioteca solo se añade si no hay ninguno registrado:

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

El proveedor devuelve una lista de aplicaciones y sus URL de callback. El `TccProvisioningOrchestrator` llama a Try/Confirm/Cancel en cada una.

> **Por defecto, `CallbackUrl` debe ser enrutable públicamente.** Authagonal la valida al escribirla y de nuevo en cada solicitud que hace, y rechaza los destinos de loopback, RFC1918, link-local y `.internal`/`.local` (un callback de aprovisionamiento es una URL que obtiene el servidor). Una aplicación de aprovisionamiento que se ejecuta dentro de su propia red es un despliegue admitido: indíquela en [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard).

### API de administración {#admin-api}

Las aplicaciones guardadas en el almacén se gestionan en `/api/v1/provisioning/apps` (política `IdentityAdmin`; todos los cambios se auditan):

| Ruta | Comportamiento |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`. La clave de API nunca se devuelve, solo `hasApiKey`. `limit` es la cuota de aplicaciones, nulo cuando no hay ninguna. |
| `POST /` | Crear. `name` y `callbackUrl` son obligatorios; `apiKey`, `tryTimeoutSeconds` y `receiveGroups` (`false` por defecto) son opcionales. Se genera un `appId` de 12 caracteres. Si se supera la cuota, `400 provisioning_app_limit`. |
| `PUT /{appId}` | Sustituye `name`, `callbackUrl` y `tryTimeoutSeconds` (`name` y `callbackUrl` vuelven a ser obligatorios). Si `apiKey` se omite o es nulo, la clave no cambia; una cadena vacía la borra. Si `receiveGroups` se omite, no cambia. `404 app_not_found` para una aplicación desconocida. |
| `DELETE /{appId}` | `{ "removed": true }`. |
| `POST /{appId}/test` | Envía a la aplicación un Try con un usuario de prueba fijo (`test-user`, `test@example.com`), con un tiempo de espera de 10 segundos. Devuelve `{ "success", "statusCode", "body" }` (cuerpo truncado a 1000 caracteres). Los fallos de conexión devuelven `success: false, statusCode: 0` en lugar de un estado de error. |

`callbackUrl` debe ser una URL `http` o `https` absoluta en un host externo, como se ha descrito antes. `tryTimeoutSeconds` se limita a un intervalo de 5 a 300 segundos. El `appId` es lo que un cliente indica en `provisioningApps`.

## Desaprovisionamiento {#deprovisioning}

Cuando se elimina un usuario mediante la API de administración (`DELETE /api/v1/profile/{userId}`) o un token con alcance de cliente lo desaprovisiona mediante SCIM (`DELETE /scim/v2/Users/{id}`, una eliminación lógica que desactiva al usuario), Authagonal llama a `DELETE {CallbackUrl}/users/{userId}` en cada aplicación en la que estaba aprovisionado el usuario, con un tiempo de espera de 10 segundos, y elimina el registro de aprovisionamiento. Se hace en la medida de lo posible: los fallos se registran, pero no bloquean la eliminación. Una aplicación que ya no está configurada se omite con una advertencia.

Un `DELETE` de SCIM [con alcance de organización](scim#organization-scoped-scim) no llama a ninguna aplicación: termina una pertenencia, y el evento de organización `organization.member.removed` lo comunica.

`ReprovisionAsync` de `IProvisioningOrchestrator` vuelve a ejecutar Try y Confirm en todas las aplicaciones, incluso donde el usuario ya está aprovisionado. La biblioteca lo usa cuando alguien toma posesión de una cuenta sin contraseña (consulte [Actualizar un usuario](user-upgrade)); un simple nuevo inicio de sesión nunca lo hace.

## Implementar los endpoints en su aplicación {#implementing-the-upstream-endpoints}

### Ejemplo mínimo (Node.js/Express) {#minimal-example-nodejsexpress}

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

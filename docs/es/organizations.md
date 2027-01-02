---
layout: default
title: Organizaciones
nav_order: 14
locale: es
---

# Organizaciones

Una organización es una empresa cliente dentro de su inquilino. Un mismo despliegue puede atender a muchas: cada una tiene su propia identidad, sus propios miembros y su propio `org_id` en los tokens que reciben sus aplicaciones.

## Descripción general {#overview}

Antes de las organizaciones, un registro de usuario llevaba una cadena `OrganizationId` (escrita por el aprovisionamiento TCC o por la vinculación de un token SCIM) y esa cadena se emitía como el claim `org_id`. No había ningún lugar donde indicar qué *era* la organización, quién pertenecía a ella ni si se podía autenticar en su nombre.

Un `Organization` le da un registro: un id opaco inmutable, un slug inmutable y único en el inquilino, un nombre para mostrar, un indicador de habilitación, un conjunto de metadatos y una sustitución de la personalización de marca. Un `OrganizationMembership` registra quién pertenece, y es lo que realmente autoriza la emisión de un token para esa organización.

**Para qué sirve.** Un ISV cuyo producto se despliega por empresa cliente (una instancia de la aplicación y una base de datos por empresa, resueltas por nombre de host) registra un inquilino y una organización por empresa cliente. Su aplicación lee `org_id` del token de acceso y rechaza todo lo que no corresponda a la instancia que está atendiendo. La decisión de enrutamiento que antes tomaba la propia aplicación la toma ahora el servidor de autorización, y la demuestra un claim firmado.

**El inquilino sigue siendo el límite de aislamiento.** Una clave de firma, un emisor, un almacén de usuarios. Una organización divide la identidad *dentro* de ese límite; no crea un segundo límite. Dos organizaciones de un mismo inquilino comparten el directorio de usuarios, y un usuario puede pertenecer a varias.

**Todavía no admitido:**

- **No hay selector de organización.** Un usuario que pertenece a varias organizaciones, en una solicitud que no nombra ninguna, recibe `account_selection_required`, un error al que la parte de confianza (RP) puede responder reintentando con un parámetro. No hay ninguna pantalla alojada que le pida elegir.
- **No hay administración delegada de organizaciones.** No existe ningún permiso que permita al propio administrador de una empresa cliente gestionar a sus miembros.

## Crear una organización {#creating-an-organization}

Las organizaciones se almacenan mediante `IOrganizationStore`. Se necesita una implementación persistente antes de poder crear ninguna. La implementación predeterminada integrada está vacía y es de solo lectura, y rechaza las escrituras con un mensaje que indica el registro que falta. Es deliberado: los registros de organización deciden la emisión de tokens, y un diccionario local del proceso seguiría emitiendo tokens en cada nodo que no hubiera visto una revocación.

Un almacén de organizaciones propio tiene que persistir `Organization.SignInRules`, `Organization.Scim` y `Organization.DomainsCheckedAt` y, en cada dominio, `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`. Un almacén de pertenencias propio tiene que persistir `GroupRoles` y `NeverAdmitted` de una pertenencia y todo su vínculo `Scim`, con `TurnedOff` y `RefusedUserName` entre sus campos. Un almacén de tokens SCIM propio tiene que persistir `ScimToken.OrganizationScoped`: un token con alcance de organización que se lee sin él se rechaza con `401`. Un almacén de grupos SCIM propio tiene que establecer un `ScimGroup.WriteId` nuevo en cada escritura, y persistirlo junto con `ScimGroup.Unconfirmed`.

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` debe coincidir con `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$`: de 1 a 64 caracteres de letras minúsculas, dígitos y guiones interiores, sin guion inicial ni final. En minúsculas porque el parámetro `organization` se pasa a minúsculas antes de buscar el slug, de modo que un slug con mayúsculas sería un valor que ninguna solicitud podría resolver nunca.

`Slug` debe ser único dentro del inquilino, y **los ids y los slugs comparten un mismo espacio de nombres**: un almacén rechaza una inserción o actualización cuyo slug ya tenga otra organización, e igualmente una cuyo slug sea igual al id de otra organización, o cuyo id sea igual al slug de otra. Dos registros que respondieran a un mismo valor harían que el parámetro `organization` designara una organización mientras todos los ids almacenados designan otra.

`Id` debe coincidir con `^[A-Za-z0-9._~-]{1,200}$`: la misma forma que el parámetro `organization`, de modo que cualquier id siempre se puede enviar como tal. Un id fuera de esa forma es un id que ninguna solicitud puede seleccionar, y un cliente restringido a él rechazaría todas las solicitudes.

`Id` **debería** contener además al menos un carácter que un slug no admite: una letra mayúscula, `.`, `_` o `~`. Los ids y los slugs comparten un mismo espacio de búsqueda, y un valor todo en minúsculas se resuelve primero como slug, de modo que un id que a su vez tiene forma de slug podría rechazarse más adelante en la creación porque alguien ha tomado ese slug, mientras que un id con un carácter no válido para un slug nunca puede. La forma recomendada para los ids nuevos es un valor opaco con el prefijo `org_` (`org_7f3a9c`): `_` no es válido en un slug, así que el prefijo por sí solo lo garantiza. No se impone ninguna convención, y los valores que ya hay en el campo son arbitrarios: proceden de la respuesta `/try` de TCC de una aplicación descendente (`TccProvisioningOrchestrator`) o de la vinculación de un token SCIM por parte de un operador (`ScimToken.OrganizationId`, que `ScimUserEndpoints` estampa en los usuarios nuevos).

En la práctica, tanto `Id` como `Slug` son inmutables. Las partes de confianza los comparan con la instancia que atienden y los dejarán fijados en el código, por lo que cambiar cualquiera de los dos provoca una interrupción del servicio sin ningún mensaje de error. `DisplayName` se puede cambiar libremente y es lo que muestra una pantalla.

## Conceder la pertenencia {#granting-membership}

```csharp
await membershipStore.UpsertAsync(new OrganizationMembership
{
    OrganizationId = "org_7f3a",
    UserId = user.Id,
    Status = MembershipStatus.Active,
    JoinedAt = DateTimeOffset.UtcNow,
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Status` es `invited`, `active` o `suspended`. **Solo `active` autoriza la emisión de tokens.** El `OrganizationId` propio de la cuenta no procede de una pertenencia, y una `invited` no le quita nada: quien está invitado y cuya cuenta ya nombra la organización sigue recibiendo `org_id` (regla 5 más abajo). Suspender en lugar de eliminar conserva el registro de quién invitó a quién. Un cuarto valor, `removed`, solo lo escribe un [`DELETE` de SCIM](scim#accounts-and-active) del directorio de una organización, allí donde borrar la fila no mantendría fuera a la persona. No es una pertenencia: la API de miembros y SCIM no la muestran, y añadir a la persona por cualquiera de las dos escribe una fila nueva en su lugar. Un host que lea `IOrganizationMembershipStore` directamente ve estas filas y tiene que omitirlas. Un `DELETE` de un administrador sobre una fila `removed` mediante la API de miembros responde `204` y levanta el bloqueo del directorio: con la pertenencia automática activada, una persona que cumpla los requisitos vuelve a ser miembro con su siguiente token. Ninguna ruta enumera estas filas.

### Invitaciones {#invitations}

Una fila `invited` lleva `InvitedByUserId`, `InvitedAt` y los roles que se ofrecieron a la persona invitada. La API de administración escribe una cuando invita a alguien a una organización ([Invitar a personas](#inviting-people)), y un host también puede escribirla por su cuenta. La biblioteca promueve la fila a `active` (conservando los roles, quién invitó y la hora de la invitación, y estableciendo `JoinedAt`) en tres casos:

- **Al aceptar la invitación.** Establecer una contraseña mediante el enlace de invitación confirma la dirección, y el hook de activación de la biblioteca pasa a `active` cada pertenencia `invited` de ese usuario y escribe `organization.member.joined`.
- **Al iniciar sesión mediante una conexión SAML u OIDC limitada a una organización.** Que el propio IdP de la organización responda por la persona acepta la invitación (`FederatedOrganizationBinding`, 0.30.2). Sin esto, la barrera de pertenencia negaría un token a una persona invitada que solo inicia sesión mediante SSO.
- **Pertenencia automática** (más abajo), cuando el usuario cumple los requisitos. Solo marca `JoinedAt` en un inicio de sesión de la propia persona.

Un [directorio](scim#changing-people) solo cambia la dirección de una persona cuando no tiene ninguna **invitación abierta**, de ninguna organización. Una invitación está abierta desde que se invita hasta que la persona la acepta, y la cierran:

- que la persona siga un enlace recibido por correo (confirmación de correo, restablecimiento de contraseña o invitación): todas las invitaciones abiertas de la cuenta;
- un inicio de sesión mediante la conexión SAML u OIDC de la propia organización: la de esa organización;
- un inicio de sesión propio en el que la [pertenencia automática](#verified-domains-and-automatic-membership) admite a la persona, o la encuentra ya como miembro activo: la de esa organización;
- que un administrador añada al miembro como `active` o lo ponga en `active`: la de esa organización.

Nada de lo que hace un directorio la cierra (crear, `active: true`, `PUT`, `PATCH`), ni tampoco quitar al miembro (un directorio o un administrador), ni volver a añadirlo. Mientras está abierta, la pertenencia está en `invited`, o tiene `InvitedAt` y no tiene `JoinedAt`. Si un administrador devuelve a `invited` a un miembro que había aceptado, se abre una nueva. Para ello se vacía `JoinedAt`. Cambiar una pertenencia no registra nada sobre la dirección, así que el que volver a enviar la invitación conserve su contraseña, sus factores y sus inicios de sesión externos depende de la aceptación que conste para su dirección (véase más abajo). Cuando desaparece una pertenencia con una invitación abierta, la cuenta lo anota en el atributo `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}`. Eliminar la organización deja igualmente abierta su invitación, con una excepción, para una fila de membresía que aún existe cuando se elimina la organización: cuando en la cuenta consta una aceptación para la dirección que tiene ahora, o cuando el directorio de una organización creó la cuenta y sigue vinculado a ella, no se escribe ninguna nota, se quita una anterior de esa organización y esa invitación deja de estar abierta. Si ya no queda ninguna fila, la nota que dejó una retirada anterior se conserva. Algunas cuentas ya están en uso: una en la que consta una aceptación para la dirección que tiene ahora, una que ha iniciado sesión (un inicio de sesión registrado o un login externo vinculado), o una que el directorio de una organización creó y sigue vinculada a él. En una cuenta así, una nota sobre una organización que se ha eliminado desde entonces ya no cuenta como invitación abierta, así que no impide que un directorio cambie la dirección. En cualquier otra cuenta sigue contando. Si no le queda sitio para esa nota y no se conserva ninguna membresía retirada, el registro desaparece con la membresía. Una cuenta anota como máximo 20 organizaciones: si ya anota invitaciones abiertas de otras 20, se descarta la anotada hace más tiempo para dejar sitio a la nueva.

Una fila `suspended` o `removed` conserva su estado en todos estos casos: aceptar le marca `JoinedAt` y no cambia nada más.

### Dominios verificados y pertenencia automática {#verified-domains-and-automatic-membership}

`Organization.Domains` contiene los dominios de correo electrónico que la organización ha reclamado, cada uno un `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`, más los datos que mantiene la [nueva comprobación](#re-checking-a-verified-domain) (`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`). Cuándo la comprobación consultó por última vez las reclamaciones sanas es una sola fecha para toda la organización, `Organization.DomainsCheckedAt`. `Domain` se almacena en minúsculas, sin espacios y sin punto final. La API de administración almacena el dominio reclamado, demuestra el control con un registro DNS TXT que lleva `VerificationToken` y establece `VerifiedAt` ([Verificación de dominios](#domain-verification)). El registro tiene que seguir publicado, porque se [comprueba de nuevo](#re-checking-a-verified-domain). Un host con su propia comprobación puede registrar el dominio como verificado con `"verified": true`, lo que establece `VerifiedAt` sin comprobación de DNS y no conserva ningún `VerificationToken`, así que no se busca ningún registro; el que establece `VerifiedAt` por sí mismo deja vacío `VerificationToken` por el mismo motivo.

`Organization.AllowAutoMembership` (desactivado por defecto) permite que un usuario se una sin invitación. Cuando la organización se selecciona **explícitamente** (una concesión de actualización heredada, el parámetro `organization`, una conexión limitada a una organización o un cliente restringido exactamente a esa organización) y el usuario no tiene una pertenencia activa, se le hace miembro si se cumplen **todas** estas condiciones:

- la organización está habilitada y `AllowAutoMembership` está activado,
- `AuthUser.EmailConfirmed` es true,
- la parte del correo electrónico que sigue a la última `@`, en minúsculas, es **exactamente** igual a un dominio con `VerifiedAt` establecido y sin `LapsedAt`. Un `acme.com` verificado no admite a `user@eu.acme.com`.

`EmailConfirmed` cuenta sea cual sea la forma y el momento en que se confirmó la dirección: una cuenta confirmada con anterioridad, incluso mediante un inicio de sesión a través de otra conexión antes de que la organización verificara el dominio, cumple el requisito.

Si no hay fila, se crea como `active` sin roles; una fila `invited` se promueve; una fila `suspended` o `removed` nunca se toca. Se aplica en la autorización y en cada actualización, así que, mientras el indicador esté activado, eliminar la fila de un miembro que cumple los requisitos no lo mantiene fuera (vuelve a unirse con su siguiente token); suspéndalo en su lugar. Una organización heredada solo de `AuthUser.OrganizationId` nunca se une automáticamente. Cada unión automática se registra en el nivel Information.

En un inicio de sesión de la propia persona (autorización, o un dispositivo que ella aprueba), esto acepta su [invitación](#invitations) a la organización, también cuando la fila ya está en `active`. Una actualización y un token que pide un administrador no inician la sesión de nadie: una fila `invited` se promueve igualmente, sin `JoinedAt`, y la invitación sigue abierta hasta que la persona inicia sesión.

### Pertenencia a partir de un token SCIM {#membership-from-a-scim-token}

Un token SCIM emitido con `organizationId` estampa ese valor como `org_id` en cada usuario que crea. `POST /api/v1/scim/tokens` rechaza con `400 unknown_organization` un `organizationId` que no designa ninguna organización (con `400 invalid_request` uno mal formado), igual que una conexión SSO, de modo que un token emitido mediante la API de administración nunca lleva una etiqueta que ninguna organización lista. Cuando el id designa una organización, la creación también escribe una pertenencia `active` sin roles y registra en la auditoría `scim.organization_member_added`. Un token que ya lleva un id que no designa nada se queda en una simple etiqueta. Solo en la creación: una sincronización posterior no vuelve a etiquetar ni añade miembros. Consulte [SCIM](scim#tagging-a-connectors-users-with-an-organization).

Un token así no está limitado a la organización. Una credencial [con alcance de organización](scim#organization-scoped-scim) sí lo está, y aprovisiona sus miembros y grupos.

### Listar y eliminar {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` e `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` devuelven una página (`Items` y un `NextCursor` opaco, null en la última página). `limit` se limita al rango 1..200 y un cursor mal formado lanza `ArgumentException`. El cursor está basado en el conjunto de claves, por lo que una fila añadida o eliminada entre lecturas nunca desplaza ni repite una página. Ambos métodos tienen implementaciones predeterminadas sobre los listados sin paginar, de modo que un almacén personalizado sigue compilando; los almacenes de Azure Table los sobrescriben con una consulta de rango en el servidor.

Eliminar un usuario mediante el `DELETE /api/v1/profile/{userId}` de administración, el `DELETE /scim/v2/Users/{id}` de SCIM de un token con alcance de cliente o la vía de recuperación de SCIM también elimina todas las pertenencias que tiene (`AccountArtefactPurge.PurgeAsync` con un `IOrganizationMembershipStore`; la sobrecarga de tres almacenes no purga ninguna). Un host con su propia vía de eliminación también debe pasar el almacén de pertenencias, o las organizaciones seguirán listando al miembro eliminado.

## Administrar organizaciones por HTTP {#administering-over-http}

La API de administración (`AdminApi:Enabled`, el ámbito de administración) gestiona organizaciones, pertenencias, dominios e invitaciones. La página [API de administración](admin-api#organizations) da cada solicitud, cada estado de éxito y cada código de error; en resumen:

| Rutas | Finalidad |
|---|---|
| `GET /api/v1/organizations`, `POST /api/v1/organizations` | Listar (paginado) y crear |
| `GET /api/v1/organizations/{idOrSlug}`, `PUT /api/v1/organizations/{id}`, `DELETE /api/v1/organizations/{id}` | Leer, actualizar, eliminar (los miembros, los grupos SCIM de la organización y sus tokens SCIM con alcance de organización se eliminan con ella) |
| `GET /api/v1/organizations/{id}/members`, `POST /api/v1/organizations/{id}/members`, `PUT /api/v1/organizations/{id}/members/{userId}`, `DELETE /api/v1/organizations/{id}/members/{userId}` | Listar, añadir, cambiar estado y roles, quitar |
| `POST /api/v1/organizations/{id}/domains`, `POST /api/v1/organizations/{id}/domains/{domain}/verify`, `DELETE /api/v1/organizations/{id}/domains/{domain}` | Reclamar, demostrar y liberar un dominio de correo |
| `GET /api/v1/organizations/{id}/events` | Los [eventos](#organization-events) registrados de la organización, del más reciente al más antiguo (404 salvo que los eventos estén activados) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | Leer, establecer y borrar las reglas de inicio de sesión de la organización |
| `GET /api/v1/organizations/{id}/scim`, `PUT /api/v1/organizations/{id}/scim`, `DELETE /api/v1/organizations/{id}/scim` | Leer, establecer y borrar la [configuración de SCIM](admin-api#scim-settings) de la organización |
| `POST /api/v1/organizations/backfill` | Convertir los valores heredados de `OrganizationId` en organizaciones |
| `GET /api/v1/profile/{userId}/organizations` | Las organizaciones a las que pertenece un usuario |
| `POST /api/v1/profile/invite`, `POST /api/v1/profile/{userId}/resend-invite` | Invitar a alguien por correo, reenviar la invitación |

Con los almacenes SQL, DynamoDB y Azure Table de la biblioteca, una actualización que coincide con el borrado de la organización responde `404 organization_not_found`: no vuelve a escribir la organización.

Una organización eliminada mientras se está añadiendo a alguien no se queda con nadie. La API de miembros, una invitación, un alta SCIM, la pertenencia automática, la propia conexión SSO de la organización y el relleno retroactivo (backfill) vuelven a leer la organización una vez escrita la fila, y retiran la fila cuando la organización ha desaparecido. La API de miembros y una invitación responden entonces `404 organization_not_found`, y la invitación elimina la cuenta que creó. El directorio de una organización responde `404`. Cuando la pertenencia automática estaba incorporando a alguien, la solicitud se responde como para una organización que no existe. El alta SCIM de un token de ámbito de cliente crea igualmente la cuenta, sin la organización. El backfill no cuenta la pertenencia. Un inicio de sesión a través de la propia conexión de la organización se completa, pero la sesión queda ligada a esa organización: la autorización la rechaza con `access_denied`, como con cualquier sesión cuya organización de la conexión ya no existe. Lo mismo vale para una conexión que todavía nombra una organización eliminada antes, que tampoco deja ninguna pertenencia.

Un fallo responde `{ "error": "<code>", "error_description": "..." }` con `400` (entrada no válida), `404` (no encontrado), `409` (conflicto) o `502` (`invite_email_failed`). Una organización es un único elemento almacenado, dominios, metadatos y marca incluidos, así que una mayor de lo que admite el proveedor de almacenamiento (en Azure Tables, 64 KiB en una propiedad o 1 MiB en total; en DynamoDB, 400 KB) es `400 organization_too_large`.

## Verificación de dominios {#domain-verification}

`POST /api/v1/organizations/{id}/domains` con `{ "domain": "acme.com" }` reclama el dominio, sin verificar, y responde `201` con el registro que hay que publicar: `recordName` (`_authagonal-org.acme.com`) y `recordValue` (`authagonal-org-verify=<token>`). El token son 256 bits aleatorios, uno por reclamación. Publique un registro TXT con ese nombre y exactamente ese valor, y luego llame a `POST /api/v1/organizations/{id}/domains/acme.com/verify`.

Una coincidencia establece `VerifiedAt` y escribe `organization.domain_verified`. Un fallo es `409 verification_failed`, nunca un `200` con `verified: false`, y su descripción detalla el nombre y el valor del registro que hay que publicar y lo que se encontró. Verificar un dominio ya verificado lo devuelve sin cambios, salvo que haya caducado: entonces el registro se consulta de nuevo y una coincidencia anula la caducidad y escribe `organization.domain_recovered`. Un dominio pertenece como máximo a una organización, verificado o no (`domain_taken`). Quitar un dominio detiene las futuras incorporaciones automáticas y no expulsa a nadie.

La lectura de DNS pasa por `ITxtResolver` (`Authagonal.Core.Services`): `ResolveTxtAsync(name, ct)` devuelve los valores TXT publicados en un nombre, una lista vacía cuando los servidores del nombre responden que no hay ninguno, y lanza una excepción cuando la consulta falla (se informa como `verification_failed`; el texto de la excepción nunca se devuelve). El valor predeterminado lee DNS real mediante DnsClient y une las cadenas de caracteres de un registro en un solo valor. Se registra con `TryAdd`, así que un resolvedor que registre antes de `AddAuthagonal()` (uno interno, DNS sobre HTTPS) prevalece. Un resolvedor propio no debe tener caché: cada llamada tiene que preguntar al DNS, o un registro ya eliminado se seguirá encontrando.

### Nueva comprobación de un dominio verificado {#re-checking-a-verified-domain}

Un dominio puede cambiar de manos, así que la prueba no vale para siempre. Aproximadamente una vez al día, el servidor vuelve a consultar el registro de cada dominio verificado. Un dominio está sano mientras no esté fallado ni caducado. Los dominios sanos de una organización que no llevan un `lastConfirmedAt` propio (véase más abajo) se consultan juntos: cuando a uno le toca, se consultan todos en la misma ejecución. A un dominio sano que sí lo lleva le toca según esa fecha, y no hace que le toque a ningún otro. A un dominio ausente o caducado le toca según su propio último fallo. Una consulta termina de una de tres maneras:

- **Encontrado**: el registro está y lleva el token de la reclamación. No se escribe nada en un dominio sano sin fecha propia: cuando terminan las consultas de la organización, una sola escritura pone su `DomainsCheckedAt` en el momento en que empezaron, así que un día de comprobaciones sanas es una escritura para la organización, tenga los dominios que tenga. Un dominio sano cuya comprobación no se completó (una consulta fallida que no se contó, o un almacén que falló) no retiene esa escritura: la escritura le da un `LastConfirmedAt` propio, la fecha que mostraba antes, y se vuelve a consultar por sí solo cuando le toca según esa fecha, por regla general en la siguiente ejecución. Cuando la fila de la organización no tiene sitio para esas fechas, `DomainsCheckedAt` se escribe sin ellas, y ese dominio figura entonces como confirmado en el momento de la ejecución. Cuando no se completaron más de diez comprobaciones de una organización, lo que falla es el resolvedor o el almacén: no se escribe nada, y la siguiente ejecución los vuelve a consultar todos. Tampoco se escribe nada cuando no se encontró ningún registro, con una excepción: cuando todas las comprobaciones se completaron y un fallo no encontró sitio en la fila de la organización, `DomainsCheckedAt` se escribe de todos modos, para que, de esos dominios, los que no llevan un `lastConfirmedAt` propio no se vuelvan a consultar en cada barrido. Cuando todos los dominios sanos llevan una fecha propia, esta escritura no se hace. A un dominio que se había echado en falta o había caducado se le borran los fallos y recibe un `LastConfirmedAt`, que desaparece en la siguiente escritura de `DomainsCheckedAt` cuya ejecución encuentre su registro. Una ejecución que solo consulta dominios con fecha propia, en una organización que también tiene dominios sanos sin ella, deja `DomainsCheckedAt` como está y fecha los que encontró.
- **Ausente**: el DNS responde que el nombre no existe, que no tiene ningún registro TXT o que ninguno de sus registros contiene el token. Una consulta fallida también puede contar como fallo (véase más abajo). El primer fallo establece `FirstMissedAt` y además guarda en la reclamación, como `LastConfirmedAt`, cuándo se encontró el registro por última vez (si el registro de la organización tiene sitio para ello); `MissedChecks` cuenta los fallos. El dominio **caduca** (`LapsedAt`) cuando el registro ha faltado durante todo el periodo de gracia, 7 días de forma predeterminada, y al menos tres comprobaciones no lo han encontrado. El plazo de gracia se mide desde `FirstMissedAt` hasta una comprobación posterior que tampoco encuentra el registro, y solo entre comprobaciones separadas por no más que el plazo de gracia, o que el doble de `IntervalHours` cuando esto es más largo: si el último fallo queda más atrás, `FirstMissedAt` y `MissedChecks` empiezan de nuevo. Por tanto, cuando las comprobaciones de un dominio se separan más que ambos, porque cada ejecución abarca demasiado pocas para el número de dominios, nada caduca: aumente `Organizations:DomainRecheck:MaxLookupsPerRun` o el plazo de gracia. Con el barrido por defecto y suficientes consultas por ejecución, un dominio cuyo registro sigue ausente caduca dentro del periodo de gracia más unos dos intervalos, y un barrido por cada comprobación, desde el primer fallo; tres comprobaciones tienen que no encontrarlo, por corto que sea el periodo de gracia. Con `GraceDays` `0`, tres fallos hacen caducar el dominio por separados que estén.
- **Fallida**: un tiempo de espera agotado, `SERVFAIL`, `REFUSED`, ningún resolvedor, una remisión (referral) o cualquier otra cosa que no diga nada sobre el nombre. Entonces el servidor consulta un nombre de control, `Organizations:DomainRecheck:ControlName` (`example.com` de forma predeterminada), que ningún reclamante controla. Si el nombre de control obtiene respuesta, el DNS del servidor funciona y solo falla el nombre de este dominio: la comprobación cuenta como fallo, con el mismo periodo de gracia y las mismas filas de auditoría. Si la consulta de control también falla, no cambia nada y el dominio sigue pendiente, así que una ejecución posterior lo vuelve a comprobar. Esto no tiene límite de tiempo: mientras el nombre de control no pueda obtener respuesta, una consulta fallida nunca se cuenta y ningún dominio caduca por ella, por mucho que dure, y cada ejecución registra una advertencia por cada dominio en esa situación. Así, un servidor que no puede hacer consultas DNS nunca hace caducar un dominio, y el titular de un dominio no puede mantener viva una prueba antigua haciendo que la consulta falle. Esto último solo se cumple si el resolvedor deja en algún momento de servir un registro vencido: uno configurado para servir registros vencidos sin límite sigue respondiendo con el registro antiguo cuando la consulta falla, y entonces el registro se encuentra.

Con un dominio caducado ya nadie se incorpora automáticamente por su dirección, y el directorio de la organización no añade a nadie nuevo cuyo `userName` esté en él o en uno de sus subdominios (un subdominio verificado por sí mismo se juzga por su propia reclamación). Un `POST` no aplica esa regla a la dirección de `emails`: una cuenta que crea con una dirección de un dominio caducado, o ajena a los dominios verificados de la organización, queda con esa dirección sin confirmar, salvo que una aplicación de aprovisionamiento responda `emailVerified`. Un `PUT` o `PATCH` con `active: true`, para quien no sea ya un miembro activo o suspendido, sí la aplica también a la dirección actual de la cuenta (véase [SCIM](scim#organization-scoped-scim)). Las conexiones OIDC y SAML propias de la organización siguen añadiendo miembros como antes, tanto si las reglas de inicio de sesión las fijan a un inquilino o a un dominio alojado como si no. La organización conserva lo que tiene: sigue teniendo el dominio, así que ninguna otra puede reclamarlo, `VerifiedAt` se conserva, y la caducidad por sí sola no quita nada a los miembros existentes: sus sesiones y pertenencias se mantienen (los dos párrafos siguientes dicen lo que aún puede encontrar un cambio de dirección o un inicio de sesión posterior). Volver a publicar el registro anula la caducidad en la siguiente comprobación, o de inmediato con `POST /api/v1/organizations/{id}/domains/{domain}/verify`. El token SCIM de la organización se niega a añadir, con un `POST` o con `active: true`, un usuario cuyo `userName` esté en el dominio y que no sea ya un miembro activo o suspendido, no incorpora una cuenta de otro lugar por una dirección de ese dominio y no confirma esa dirección. Un miembro que el directorio aún no ha nombrado queda vinculado a él. Las [reglas de inicio de sesión](#sign-in-rules) del dominio siguen aplicándose.

Un directorio que pasa a un miembro a otra dirección del dominio caducado (un correo nuevo, o un `userName` nuevo cuando el anterior era el correo) deja esa dirección sin confirmar, porque nada la avala, aunque la anterior estuviera confirmada. Como tras cualquier [cambio de dirección](scim#a-change-of-address) hecho por un directorio, nada de lo que la cuenta tenía la abre hasta que se demuestre la nueva dirección: el inicio de sesión con contraseña responde `403 address_changed`. Un inicio de sesión de empresa que la cuenta ya tiene puede demostrarla, y la dirección sigue sin confirmar. Cuando el servidor exige una dirección confirmada para iniciar sesión, como hace de forma predeterminada, el inicio de sesión con contraseña responde entonces `403 email_not_confirmed` hasta que la dirección se confirme, cosa que hace un enlace de restablecimiento de contraseña enviado a ella. Un primer inicio de sesión con un inicio de sesión que la cuenta no tenía la trata como una que nunca confirmó su correo: sus métodos de inicio de sesión [empiezan de nuevo](self-service-sso#adopting-an-account-that-never-confirmed-its-email).

La conexión SSO propia de la organización ya no adopta, en virtud de un dominio caducado, [una cuenta que pertenece a otra organización](self-service-sso#an-account-that-belongs-to-another-organization). Por eso, a un miembro de dos organizaciones cuyo subject de OIDC o NameID de SAML cambia, la conexión de esta organización lo rechaza mientras el dominio está caducado y lo admite mientras está verificado. Esto alcanza también a los miembros de la propia organización: un miembro activo que además pertenece a otra organización y que aún no ha iniciado sesión a través de la conexión es rechazado con `access_denied`. Cuando una [regla de inicio de sesión](#sign-in-rules) del dominio solo permite esa conexión, también se rechazan el inicio de sesión con contraseña y su restablecimiento, así que no puede entrar hasta que se vuelva a encontrar el registro o un administrador vincule la cuenta ([`POST /api/v1/profile/{userId}/identities`](admin-api)). A un miembro así cuya dirección ha cambiado su directorio se le rechaza también con un inicio de sesión que la cuenta ya tiene, hasta que la dirección se [demuestre](scim#a-change-of-address) de otro modo. Un `PUT` o `PATCH` de su directorio que activa a alguien cuya creación nunca se completó se rechaza como una creación, con `400 invalidValue`.

**Limitación conocida.** En los almacenes DynamoDB y Azure Table una organización es un único elemento con un límite de tamaño. Una guardada tan cerca de ese límite que no cabe ni la forma más pequeña de un fallo (véase más abajo) no registra ningún fallo y no caduca: cada ejecución que consulta un dominio así registra una advertencia de que no hay sitio. Reduzca la organización y una ejecución posterior lo registrará.

El token es público mientras el registro está publicado; es un límite de cualquier prueba por DNS. Un titular posterior del dominio que lo haya anotado puede publicarlo de nuevo: el registro se encuentra entonces, lo que también anula una caducidad. Quitar el dominio de la organización pone fin a la reclamación de forma definitiva, porque reclamarlo otra vez genera un token nuevo. Un resolvedor recursivo también puede seguir respondiendo desde su caché hasta que venza el TTL del registro, así que un registro eliminado todavía puede encontrarse durante ese tiempo. Un resolvedor configurado para servir registros vencidos también responde más allá del TTL y, sin un límite para ello, un registro antiguo puede seguir encontrándose para siempre: el resolvedor que use el servidor tiene que limitarlo.

El primer fallo y la caducidad se registran como advertencia y se auditan (`organization.domain_missed`, `organization.domain_lapsed`), y se escribe `organization.domain_recovered` cuando el registro vuelve a encontrarse. La API de administración devuelve del dominio `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks` y `lapsedAt`, y `domainsCheckedAt` de la organización. `lastConfirmedAt` es cuándo se encontró el registro por última vez. Una fecha que lleva la propia reclamación lo dice, diga lo que diga `domainsCheckedAt`; un dominio sano que no lleva ninguna muestra el `domainsCheckedAt` de la organización o, si es posterior, su `verifiedAt`. Una reclamación que un administrador hizo con `"verified": true` no tiene token de verificación, nunca se consulta y muestra `null`. `verified` sigue siendo `true` en un dominio caducado. Cada comprobación que no se haya podido completar se registra como advertencia, con la organización del dominio y cuándo se confirmó este por última vez. Un registro encontrado no ocupa sitio en el registro de la organización, pero anotar un fallo sí. Un fallo o una caducidad que no caben se intentan una vez más en su forma más pequeña: un fallo sin `lastConfirmedAt`, y una caducidad solo como `lapsedAt` y `lastMissedAt`, sin `firstMissedAt`, `missedChecks` ni `lastConfirmedAt`. Esa caducidad ocupa menos que el fallo anotado antes, así que un dominio cuyo fallo se anotó tiene sitio para caducar. Cuando no cabe ni la forma más pequeña de un fallo, no se anota y el dominio no caduca hasta que haya sitio. Su `lastConfirmedAt` se queda en su propia fecha cuando la reclamación lleva una; cuando no lleva ninguna, sigue figurando como confirmado en el `domainsCheckedAt` de la organización aunque no se haya encontrado su registro. Cada ejecución advierte, con su nombre, de hasta diez dominios de una organización cuyo fallo no pudo anotar, y después dice cuántos más hay. Cuando no hay sitio ni siquiera para `DomainsCheckedAt`, una advertencia lo dice y los dominios se vuelven a consultar en cada ejecución. Elimine los dominios que ya no se necesiten. Una edición de un administrador guarda la organización tal como la leyó, así que una hecha mientras se anotaba una comprobación o un `verify` puede deshacer lo que se acababa de anotar: el resultado de una comprobación lo vuelve a anotar la siguiente. Un primer `verify` que una edición deshizo deja la reclamación sin verificar, y ninguna comprobación mira una reclamación sin verificar: vuelva a llamar a `verify`.

Solo se vuelve a comprobar una reclamación que tenga `VerifiedAt` y también `VerificationToken`. Si un host estableció por sí mismo `VerifiedAt` en una reclamación que tiene token, se comprueba como cualquier otra: borre el token o desactive la comprobación. En los almacenes SQL, DynamoDB y Azure Table, una fila de organización que no se puede leer se omite y se registra, y sus dominios no se vuelven a comprobar hasta que se repare.

**Después de actualizar.** La comprobación está activada de forma predeterminada. Una reclamación verificada por una versión anterior cuenta como confirmada por última vez en su `VerifiedAt`, así que se consulta poco después del primer arranque. Si su registro TXT se ha eliminado desde entonces, el dominio deja de incorporar miembros nuevos automáticamente aproximadamente una semana después. Para restaurarlo, vuelva a publicar el registro (la API de administración da `recordName` y `recordValue` del dominio). Para desactivar la comprobación, ponga `Organizations:DomainRecheck:Enabled` en `false`; un dominio que ya ha caducado sigue caducado hasta que se verifique de nuevo. Los demás ajustes están en [Configuración](configuration#verified-domain-re-check).

**Quién la ejecuta.** `AddAuthagonal` ejecuta la comprobación como servicio alojado en el líder del clúster. Un host construido sobre `AddAuthagonalCore`, por ejemplo uno multiinquilino, no recibe el servicio: llame a `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` en un solo nodo, dentro del ámbito de cada inquilino, devolviendo el `NextCursor` de ese inquilino en su siguiente llamada.

Si el resolvedor del servidor responde que un nombre no existe cuando en realidad no lo sirve (DNS de horizonte dividido o con filtrado), eso cuenta como fallo: registre su propio `ITxtResolver` o desactive la comprobación. El nombre de control debe ser uno que falle siempre que el servidor no pueda llegar al DNS en el que están los dominios reclamados. Cambie `Organizations:DomainRecheck:ControlName` solo cuando el resolvedor del servidor responda por los dominios reclamados y no por `example.com`. Un nombre que solo sirve un resolvedor interno obtendría respuesta mientras fallan todos los dominios públicos, y esos dominios caducarían.

Durante una actualización progresiva, un nodo antiguo que guarda una organización descarta los campos nuevos. El periodo de gracia empieza entonces de nuevo, y un dominio caducado admite miembros hasta que vuelve a caducar. Los nodos antiguos ignoran la caducidad.

**Verificado sin prueba de DNS.** Un host que ya tiene su propia prueba de un dominio, o que importa dominios verificados desde otro sistema, se salta el registro TXT: `POST /api/v1/organizations/{id}/domains` con `{ "domain": "acme.com", "verified": true }` registra la reclamación como verificada de inmediato, sea nueva o una reclamación sin verificar que ya existía, y establece `VerifiedAt`. El dominio de otra organización sigue dando `409 domain_taken`, y sin la marca una reclamación sigue sin verificar. La fila de auditoría es `organization.domain_added` (reclamación nueva) o `organization.domain_verified` (reclamación existente); su detalle termina en `proof=none`. La reclamación no conserva ningún token de verificación: no hay registro que publicar y la nueva comprobación la deja como está. Una reclamación ya verificada conserva su token y se sigue comprobando, y `"verified": true` no levanta una caducidad. En una reclamación sin token, `recordValue` es una cadena vacía; `verify` sobre una reclamación así que esté sin verificar o caducada primero le asigna un token y responde `409 verification_failed` con el registro que hay que publicar.

### Qué significa un dominio verificado para el inicio de sesión único {#what-a-verified-domain-means-for-single-sign-on}

Un dominio verificado pertenece a su organización. Una conexión SSO que pertenece a **otra** organización
no puede adoptar una cuenta en ese dominio ni crear una. Una conexión de nivel de inquilino cuyo `AllowedDomains`
incluye el dominio adopta una cuenta existente y crea una confirmada. Una conexión de nivel de inquilino sin
`AllowedDomains` no adopta ninguna cuenta allí, y crea a un usuario desconocido con el correo sin confirmar. Una
cuenta ya vinculada a un sujeto del IdP de origen no se vuelve a evaluar, salvo que un [cambio de dirección](scim#a-change-of-address) hecho por un directorio esté sin demostrar. La regla completa está en
[Dominios que una organización ha verificado](self-service-sso#domains-an-organization-has-verified).

Un dominio que ninguna organización ha verificado no está protegido: reclamarlo sin verificarlo no cambia nada
sobre qué conexiones pueden hablar por él. Aun así, la conexión propia de una organización no adopta allí
[una cuenta que pertenezca a otra organización](self-service-sso#an-account-that-belongs-to-another-organization).

## Backfill {#backfill}

Antes de las organizaciones, `AuthUser.OrganizationId` era texto libre. `POST /api/v1/organizations/backfill` agrupa a los usuarios por esa cadena exacta y crea una organización por cada valor distinto, con una pertenencia `active` (sin roles) para cada usuario. El slug es el valor en minúsculas con cada serie de otros caracteres reducida a un guion (`-2`, `-3` y así sucesivamente si hay una colisión), el nombre para mostrar es el propio valor y la organización queda marcada con la clave de metadatos `legacyOrganizationId`. El cuerpo es `{ "dryRun": true }`; **una ejecución en seco es el valor predeterminado**, también sin cuerpo alguno, y no escribe nada.

Ejecutarlo de nuevo es idempotente: una organización ya marcada para un valor se reutiliza, incluso tras un cambio de nombre, y un usuario que ya tiene una pertenencia se cuenta en `usersSkipped`. La respuesta incluye `dryRun`, `organizationsCreated`, `membershipsCreated`, `usersSkipped`, `organizations` (las primeras 50, cada una con `legacyValue`, `slug` y `users`) y `truncated`. Una ejecución examina como máximo 50 000 usuarios; `truncated: true` significa que hay que volver a ejecutarla. Una ejecución real escribe `organization.backfill`.

## Invitar a personas {#inviting-people}

`POST /api/v1/profile/invite` acepta `email` (obligatorio), `firstName`, `lastName`, `locale`, `organizationId` y `organizationRoles`. Crea la cuenta de inmediato, sin confirmar y sin contraseña utilizable, y envía un enlace por correo; la respuesta es `200` con `{ "userId", "email" }`. Con `organizationId` también escribe una pertenencia `invited` con los roles, `InvitedByUserId` (el administrador que llama) e `InvitedAt`, y el correo nombra la organización y lleva su marca ([Personalización de marca](branding#organisation-branding-in-invitation-emails)). Todo lo relativo a la organización se comprueba antes de que exista la cuenta, de modo que una invitación rechazada no deja un usuario huérfano. Solo se pueden invitar cuentas nuevas: una dirección existente es `409 user_already_exists`, y un usuario existente se incorpora mediante `POST /api/v1/organizations/{id}/members`.

El enlace lleva un grant `password_reset` de un solo uso que dura siete días y que canjea el `POST /api/auth/reset-password` existente; no hay un segundo endpoint de canje. Establecer la contraseña confirma la dirección y dispara `IAuthHook.OnEmailConfirmedAsync`, y el hook de activación de la propia biblioteca pasa a `active` cada pertenencia `invited` del usuario (conservando los roles, quién invitó y la hora de la invitación, y estableciendo `JoinedAt`) y escribe `organization.member.joined`, con el nuevo miembro como actor. Una fila `suspended` o `active` no se toca, un fallo del almacén se registra y nunca hace fallar la confirmación, y el hook es idempotente. Se ejecuta allí donde la biblioteca dispara `OnEmailConfirmedAsync`, sean cuales sean los hooks que registre su host.

`POST /api/v1/profile/{userId}/resend-invite` genera un enlace nuevo y lo envía: `404 user_not_found`, `400 already_accepted` una vez confirmada la dirección (use en su lugar un restablecimiento de contraseña, cuyo correo solo se envía a una cuenta que tiene contraseña) y `502 invite_email_failed` cuando el envío lanza una excepción. Una cuenta cuya [dirección cambió un directorio](scim#a-change-of-address) no cuenta como confirmada ni como aceptada hasta que se demuestre la nueva dirección: el enlace se envía y lo que la cuenta tenía se elimina primero. Cuando en la nueva dirección no se puede iniciar sesión con ninguna contraseña porque su dominio está encaminado a una conexión, la respuesta es en su lugar `409 address_confirmation_required` y no se elimina nada: [confirme la dirección](scim#what-an-administrator-can-do). Toda cuenta que todavía no esté confirmada recibe la misma respuesta cuando una [regla de inicio de sesión](#sign-in-rules) del dominio de su dirección excluye la contraseña, ya que el enlace establece una contraseña y eso se rechaza ahí: no se elimina nada y no se envía ningún correo. La primera invitación es más indulgente: un envío fallido se registra y el usuario y el enlace existen, porque la invitación se puede reenviar. Una invitación reenviada nombra la organización cuando el usuario tiene exactamente una pertenencia `invited`. **Compruébelo antes de reenviar a una dirección que nunca se confirmó:** salvo que en la cuenta conste una aceptación para la dirección que tiene ahora, el reenvío elimina primero su contraseña, sus inicios de sesión externos, sus segundos factores, sus sesiones y sus grants, salvo los enlaces de contraseña y de invitación ya enviados, y la persona los vuelve a configurar mediante el enlace nuevo. Una aceptación se registra para una sola dirección, como un resumen (digest) de ella, y solo cuenta mientras la cuenta tenga esa dirección: una cuenta trasladada a otra dirección tiene que aceptar de nuevo, y una que vuelve a la anterior solo se reconoce otra vez si entretanto no se registró nada para otra dirección, porque una cuenta guarda un único registro de este tipo. Se registra cuando se sigue un enlace de confirmación o de contraseña enviado por correo (aceptar una invitación sigue uno), cuando un administrador confirma la dirección (`POST /api/v1/profile/confirm-email`, o `emailConfirmed: true` en `PUT /api/v1/profile`), en un inicio de sesión a través de una conexión de confianza para la dirección que tiene la cuenta (cuando el inicio de sesión afirma esa dirección, el proveedor no dice `email_verified: false` y el dominio no está encaminado a otra conexión), y cuando a una dirección confirmada se le quita esa condición: por `emailConfirmed: false`, un cambio de nombre hecho por un directorio, o una importación o migración. Añadir a alguien a una organización, o poner una pertenencia como activa, no dice nada de la dirección y no registra nada. Un reenvío que encuentra que, mientras se ejecutaba, se hizo ese registro o se confirmó la dirección responde `already_accepted` y no envía nada. Quien acepta después de la última escritura del reenvío en la cuenta conserva aquello con lo que aceptó, y el correo se envía igualmente. Una eliminación ya empezada se termina: la contraseña puesta al seguir un enlace enviado por correo se conserva, mientras que un inicio de sesión que registra su aceptación después de borrada la contraseña y antes de quitados los accesos externos se queda sin ambos, y al enviar la invitación de nuevo se envía un enlace y no se elimina nada. Ninguna versión anterior escribió este registro, así que una cuenta de una versión anterior que siga sin confirmar no lo tiene: el reenvío la empieza de cero y la persona vuelve a aceptar desde el correo. Eso incluye a quien fue invitado en v0.32.0 y aceptó solo iniciando sesión a través de la conexión OIDC o SAML de su organización, sin seguir nunca el enlace enviado, salvo que un inicio de sesión posterior a la actualización haya registrado su dirección como se describe arriba (iniciar sesión no registra nada cuando la conexión no es de confianza para ella o el proveedor afirma otra dirección); una cuenta que aceptó con el enlace y cuya dirección un administrador marcó después como no confirmada; y una cuenta importada o creada por un administrador y nunca confirmada, aunque se use a diario. Para que una cuenta así conserve lo que tiene, no reenvíe antes: haga que un administrador marque la dirección como confirmada con `emailConfirmed: true` en `PUT /api/v1/profile`. Cuando un directorio ha cambiado la dirección, la misma solicitud debe enviar además la nueva dirección como `email`. Un reenvío responde entonces `already_accepted` y no elimina nada. Si la cuenta tiene contraseña y ninguna [regla de inicio de sesión](#sign-in-rules) del dominio de la dirección la prohíbe, la persona puede restablecerla en su lugar, y el enlace registra la aceptación (en una cuenta cuya dirección cambiada está sin demostrar, un restablecimiento elimina lo que la cuenta tiene); de lo contrario, no se envía nada. Un enlace de invitación ya enviado sigue siendo válido mientras la cuenta tenga la dirección a la que se envió.

El correo pasa por `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)`, un miembro de interfaz con implementación predeterminada cuyo cuerpo envía el correo de restablecimiento de contraseña con el enlace de aceptación, de modo que un host con su propio `IEmailService` sigue entregando un enlace que funciona; sobrescríbalo para enviar una invitación propia. El remitente integrado redacta la invitación en el idioma del administrador que invita cuando la biblioteca lo incluye (el primer `Accept-Language` que reconoce, si no el `locale` de la solicitud), si no en el de la persona invitada y, si no, en inglés.

`IInviteLinkBuilder` (`Authagonal.Core.Services`) decide a dónde apunta el enlace: `Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`. El valor predeterminado devuelve `{issuer}/accept-invite?p=<token>`, con `&organization=<slug>` para una invitación a una organización, ambos con escape. Registre el suyo antes de `AddAuthagonal()` (se añade con `TryAdd`) para servir la página en otro sitio, como el dominio propio de una organización; la invitación y el reenvío construyen todos los enlaces a través de él.

## La página de aceptación de invitaciones {#the-accept-invite-page}

La aplicación de inicio de sesión sirve `/accept-invite` en la raíz del host, fuera de la ruta base `/login`, y el fallback de SPA del servidor independiente la sirve. Lee el token de `p`, pide una contraseña nueva dos veces, la comprueba con la política de contraseñas y la envía a `/api/auth/reset-password`. Cuando el enlace lleva `organization`, la página nombra esa organización: por su nombre para mostrar si los datos de arranque del host (`getOrganization()`) incluyen la misma organización y, si no, por el slug del enlace, que es lo que muestra el servidor independiente. Un enlace sin token muestra un mensaje de «no válido o caducado» y ningún formulario; un token desconocido o caducado muestra el mismo mensaje al enviar la contraseña. Una contraseña que el servidor rechaza (`weak_password`) muestra el mensaje del servidor. Los textos están en los once idiomas. Un host basado en el paquete npm importa `AcceptInvite` de `@authagonal/login` y lo monta en `/accept-invite`.

## Llamar a los servicios desde código {#calling-the-services-from-code}

Los endpoints son delgados: `OrganizationOperations` y `UserInviteOperations` (`Authagonal.Server.Services`, registrados con ámbito y `TryAdd`) poseen cada regla, cada código de error y cada fila de auditoría, de modo que una superficie propia del host (una ruta de portal, una herramienta) puede llamarlos y escribir las mismas filas. `OrganizationOperations` tiene `ListPageAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`, `ListMembersPageAsync`, `AddMemberAsync`, `UpdateMemberAsync`, `RemoveMemberAsync`, `AddDomainAsync`, `VerifyDomainAsync`, `RemoveDomainAsync`, `ListUserOrganizationsAsync` y `BackfillAsync`; `UserInviteOperations` tiene `InviteAsync` y `ResendInviteAsync`. `OrganizationScimOperations` tiene `GetSettingsAsync`, `SetSettingsAsync` y `ClearSettingsAsync`. Reciben el actor de auditoría como cadena y ningún tipo HTTP, y quién puede llamarlos (quién puede invitar a una organización, con qué frecuencia se puede reenviar una invitación) es política del host.

Cada una devuelve `OperationResult<T>`: `Outcome` (`Ok`, `Invalid`, `NotFound`, `Conflict` o `Failed`), `Value`, `Error` (el código), `Message`, `Fields` y `Succeeded`. La API de administración asigna los resultados a `400`, `404`, `409` y `502`. Una lista devuelve `ResultPage<T>` (`Items` y `NextCursor`). `ListUserOrganizationsAsync` y `BackfillAsync` devuelven su valor directamente.

## Reglas de inicio de sesión {#sign-in-rules}

Una organización puede fijar con qué métodos de inicio de sesión pueden entrar sus miembros. La regla es `Organization.SignInRules`; se establece por HTTP ([API de administración](admin-api#sign-in-rules)) y se guarda con la organización en cada almacén. Nulo significa sin regla: se permite cualquier método que ofrezca el host, igual que antes de existir la propiedad, y una fila escrita antes se lee como nula. Un host que no establece ninguna regla y no indica `registrationDomains` no ve cambiar ninguna respuesta.

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` enumera lo que se permite: `password`, `passkey` o el id de una conexión OIDC o SAML, de nivel de inquilino o propia de la organización. Los inicios de sesión de Microsoft, Google y Apple del host son conexiones OIDC, así que se nombran con los ids que el host les dio (`entra` y `google` arriba son solo ejemplos). Se requiere al menos uno.
- `tenantPins` asocia a una conexión OIDC de `methods` los ids de inquilino de Entra que admite: un inicio de sesión por esa conexión solo tiene éxito si el `tid` del id_token es uno de ellos (sin distinguir mayúsculas). Los inquilinos se indican en la regla y nunca se consultan.
- `hostedDomainPins` enumera conexiones OIDC de `methods` que solo admiten un id_token cuyo `hd` sea uno de los dominios verificados de la organización. Una cuenta personal de Google no lleva `hd` y se rechaza.

Un pin lee una declaración del id_token, así que solo una conexión OIDC puede llevarlo: un pin sobre una conexión SAML da `400 invalid_pin`. Mover una conexión a otra organización la saca en la práctica de la regla de la primera, y los inicios de sesión con ella se rechazan para las direcciones de esa organización, así que ponga antes una regla nueva.

### Qué regla afecta a una dirección {#which-rule-holds-an-address}

A una dirección la afecta la regla de la organización cuyo dominio **verificado** sea la coincidencia más larga con el dominio de la dirección, recorriendo las etiquetas de derecha a izquierda: a `p@eng.acme.com` la afecta un `eng.acme.com` verificado antes que un `acme.com` verificado. Solo participa una organización con regla, un dominio sin verificar no afecta a nadie, y una regla se aplica esté la organización habilitada o no. Una dirección sin regla no tiene restricciones.

Cada proceso guarda una instantánea de las reglas y los dominios verificados de las organizaciones y la reconstruye cuando supera `Cache:SignInRulesCacheSeconds` (por defecto `30`, véase [Configuración](configuration)); entre dos reconstrucciones, un inicio de sesión no lee el almacén de organizaciones. Una escritura de este proceso en una organización descarta la instantánea al instante; el cambio de otra instancia aparece dentro de ese tiempo. Una reconstrucción fallida hace fallar el inicio de sesión que la necesitaba, en lugar de juzgarlo contra ninguna regla.

### Qué dice un rechazo {#what-a-refusal-says}

Un método que la regla no permite se rechaza con el código `sign_in_method_not_allowed` y una `error_description` que nombra los métodos permitidos por su nombre visible: "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." (la respuesta de la API está en inglés). Las conexiones van primero, luego la passkey, luego la contraseña. Una conexión que la regla permite pero cuyo token no procede del inquilino o dominio alojado fijado (o no lleva `tid` ni `hd`) se rechaza con `sign_in_account_not_managed` y "Your organization requires you to sign in with your organization's Acme Entra account.". Las respuestas incluyen `allowedMethods`, y la aplicación de inicio de sesión muestra su propia traducción del código. Véase [API de autenticación](auth-api#sign-in-rule-refusals).

### Dónde se aplica una regla {#where-a-rule-is-enforced}

| Vía de entrada | Cuenta como | Un rechazo es |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`, tras la comprobación `sso_required` y antes de la de la contraseña, de modo que una contraseña incorrecta recibe la misma respuesta que una correcta |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`, tras la comprobación `sso_required` |
| La devolución de llamada OIDC | la conexión, con sus pins `tid` y `hd` | una redirección con el error, que llega a la aplicación de inicio de sesión como `?error=<code>` (a la propia aplicación cliente tras `idp_hint`, o cuando el inicio de sesión se dirigió a la conexión de una organización), antes de crear un usuario justo a tiempo |
| El ACS de SAML | la conexión | la misma redirección, antes de crear un usuario |
| `POST /api/auth/register` | `password` | `409 sso_required` hacia la conexión cuando se permite exactamente un método externo, y si no `403` |
| `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` | `password` | `403`, y no se envía ningún correo |

La regla se busca por la dirección del usuario almacenado cuando existe, y si no por la dirección que trae el inicio de sesión; un rechazo no deja nada: ni usuario ni sesión. El restablecimiento de contraseña se comprueba al canjear el token: un enlace de restablecimiento o una invitación enviados antes de la regla se rechazan después de ella, la contraseña no cambia y el token no se gasta. Aceptar una invitación pasa por el restablecimiento de contraseña, así que la regla también cubre a los invitados.

Una regla se aplica también a una cuenta cuya [dirección cambiada](scim#a-change-of-address) está sin demostrar. Cuando excluye la contraseña, no se envía ningún enlace de restablecimiento y un inicio de sesión de empresa o con passkey rechazado dice `address_changed_contact_admin`: un inicio de sesión de empresa demuestra la dirección, o un administrador la confirma.

### Una sesión se vuelve a comprobar {#a-session-is-checked-again}

Una sesión recuerda cómo se inició: su cookie lleva una declaración `sign_in_method` (`password`, `passkey`, un id de conexión o `urn:authagonal:admin-token` en un token emitido por un administrador; una conexión cuyo id es `password` o `passkey` lleva en su lugar `urn:authagonal:connection:password` o `...:passkey`, que ninguna lista de una regla nombra, así que una regla la rechaza y nunca se cuenta como el método integrado) que nunca llega a ningún token. El paso de MFA que completa un inicio de sesión conserva el método que completa, así que un inicio de sesión con contraseña terminado con TOTP sigue siendo `password`. Una cookie anterior a la declaración cuenta como la conexión de su `upstream_connection_id` si la tiene, y si no como `password`.

- **En `/connect/authorize`**, una sesión de cookie cuyo método la regla ya no permite, o cuyo `tid` o `hd` federado ya no cumple un pin, se cierra y se trata como no iniciada: `login_required` con `prompt=none`, y si no la aplicación de inicio de sesión, con la dirección del usuario como `login_hint` cuando la solicitud no traía ninguno. Una sesión cuyo método sigue cumpliéndose no se toca. Un host que sirve authorize desde `Authagonal.Protocol` obtiene la misma respuesta de `UserStoreOidcSubjectResolver.ResolveAsync`, que rechaza con `OidcRejection.LoginRequired`.
- **En el refresh**, `ResolveRefreshAsync` rechaza con `OidcRejection.AccessDenied`; eso deniega ese refresh (`400 invalid_grant`) sin revocar la concesión, así que la sesión vuelve cuando la regla vuelve a permitir el método de la sesión. El método viaja en la concesión como `OidcSubject.SignInMethod`, y el `tid` y el `hd` federados que leen los pins viajan junto a él como `OidcSubject.SignInTenantId` y `OidcSubject.SignInHostedDomain`, sin que ninguno llegue nunca a un token. Una concesión de dispositivo hereda los de la sesión que la aprueba.
- **En la aprobación del dispositivo** (`POST /api/auth/device/approve`), la sesión de cookie que aprueba se comprueba como en `/connect/authorize`: una cuyo método o pins ya no se cumplen se cierra y se responde con `401 not_authenticated`, como a un llamante sin sesión, y el código de dispositivo queda sin aprobar.
- **Un token emitido por un administrador** (`POST /api/v1/token`) se marca como `urn:authagonal:admin-token` y queda exento: nadie inició sesión, así que no hay nada que comprobar.

El canje de un código no se vuelve a comprobar, porque un código lo emite un authorize que acaba de comprobar.

### Dominios de registro {#registration-domains}

Una conexión OIDC o SAML de nivel de inquilino puede indicar `registrationDomains`, los dominios de correo cuyos dueños se dirigen a ella al registrarse. Así, una política como "todo el personal de esta empresa se registra con su conexión de Microsoft" pasa a ser configuración (`["acme.com", "acme.co.uk"]`). Solo se aplica al registrarse y después de las reglas de la organización: primero decide la regla de una organización, y una regla que permite la contraseña deja que la dirección se registre se diga lo que se diga en una conexión. Un dominio enumerado afecta a sus subdominios, gana la coincidencia más larga, y a diferencia de `allowedDomains` nunca rechaza un inicio de sesión con contraseña. La respuesta es el propio `409 sso_required` del inicio de sesión, con una `redirectUrl` que lleva la dirección como `loginHint`. Una conexión propia de la organización no puede llevarlos (`400 invalid_request`).

### La consulta sign-in-methods {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` es anónima y responde qué métodos puede usar una dirección, para que la aplicación de inicio de sesión muestre solo esos, con un aviso de que la organización limita cómo inician sesión sus miembros. Lee solo el dominio de la dirección y nunca dice si existe una cuenta. Véase [API de autenticación](auth-api#sign-in-methods).

Los endpoints son igual de delgados aquí: `OrganizationSignInRulesOperations` tiene `GetSignInRulesAsync`, `SetSignInRulesAsync` y `ClearSignInRulesAsync`, y `AddDomainAsync` acepta un `verified` opcional. `SignInRuleService` es el único punto al que consulta cada vía de entrada: `FindAsync`, `EvaluateAsync` y `EvaluateRegistrationAsync` juzgan, y `GetSignInMethodsAsync` responde a la consulta. Un host que escribe organizaciones por otra vía llama a `Invalidate()` o espera a que envejezca la instantánea.

## Acciones de auditoría {#audit-actions}

Cada escritura pasa por `IAuditLogger`, con el tipo de entidad `organization` (`user` en las dos últimas) y el sujeto del administrador que llama como actor (la [nueva comprobación](#re-checking-a-verified-domain) escribe como `system:domain-recheck`).

| Acción | Se escribe cuando | Detalle |
|---|---|---|
| `organization.created` | se crea una organización | el slug |
| `organization.updated` | se actualiza una organización | el slug |
| `organization.deleted` | se elimina una organización | el slug |
| `organization.member.added` | se añade un miembro | `user=<userId>` |
| `organization.member.updated` | cambian el estado o los roles de un miembro | `user=<userId>` |
| `organization.member.removed` | se quita un miembro | `user=<userId>` |
| `organization.member.invited` | una invitación crea la pertenencia `invited` | `user=<userId>` |
| `organization.member.joined` | una pertenencia `invited` pasa a `active` al confirmar el correo (el actor es el usuario) | `user=<userId>` |
| `organization.domain_added` | se reclama un dominio | `domain=<domain>` |
| `organization.domain_verified` | se demuestra un dominio | `domain=<domain>` |
| `organization.domain_missed` | se echa en falta por primera vez el registro de un dominio verificado | `domain=<domain>` |
| `organization.domain_lapsed` | un dominio caduca y deja de incorporar miembros automáticamente | `domain=<domain>` |
| `organization.domain_recovered` | la comprobación vuelve a encontrar un registro que faltaba, o verificar anula una caducidad | `domain=<domain>` |
| `organization.domain_removed` | se libera un dominio | `domain=<domain>` |
| `organization.sign_in_rules_set` | se establece una regla de inicio de sesión | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | se borra una regla de inicio de sesión | el slug |
| `organization.backfill` | un backfill que no es una ejecución en seco | `organizationsCreated=<n> membershipsCreated=<n>` |
| `organization.scim_settings_set` | se establece la configuración de SCIM | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | se borra la configuración de SCIM | el slug |
| `scim.organization_member_added` | un directorio SCIM añade un miembro | `<userId>` |
| `scim.organization_member_linked` | un directorio SCIM vincula un miembro | `<userId>` |
| `user.invited` | se invita a alguien | la dirección con la parte local enmascarada (`***@acme.com`) |
| `user.invite_resent` | se reenvía una invitación | lo mismo |

Las filas anteriores pasan por `AuditEntry` (`Authagonal.Core.Services`), que lleva la organización a la que se refiere una fila como un campo propio: `OrganizationId`. Véase [Filas de auditoría por organización](#audit-rows-by-organization). Las filas `scim.` tienen como actor la credencial SCIM, y [SCIM con alcance de organización](scim#audit-and-events) escribe más.

### Filas de auditoría por organización {#audit-rows-by-organization}

`IAuditLogger` tiene un miembro de interfaz predeterminado, `LogAsync(AuditEntry entry, CancellationToken ct = default)`, que reenvía sin cambios al `LogAsync(actor, action, entityType, entityId, detail, ct)` de seis parámetros. `AuditEntry` es `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`. Cada fila que la biblioteca escribe sobre una organización pasa por el nuevo miembro con `OrganizationId` establecido: las acciones `organization.*` anteriores (incluidas `organization.member.invited` de la invitación y `organization.member.joined` de la activación), la fila `scim.organization_member_added` y las demás filas de [SCIM con alcance de organización](scim#audit-and-events), y las filas de las conexiones SSO y de los tokens SCIM (`saml_connection.created`, `saml_connection.updated`, `saml_connection.deleted`, `oidc_connection.created`, `oidc_connection.updated`, `oidc_connection.deleted`, `scim_token.created` y `scim_token.revoked`) de una conexión o un token vinculados a una organización, cuyo `OrganizationId` es null cuando no lo están. Dos filas no llevan ninguno: `organization.backfill`, que abarca muchas organizaciones, y `user.invited`, que se refiere al usuario (la fila propia de la organización se escribe en la misma llamada). `user.invite_resent` lleva el id de la organización de la invitación pendiente, y ninguno cuando no hay una única organización pendiente.

Un logger que sobrescriba el miembro puede almacenar y leer filas por organización; uno que solo implemente el método de seis parámetros recibe cada fila exactamente como antes, así que un host que no cambia nada no ve ningún cambio. La biblioteca no guarda filas de auditoría propias, así que leerlas por organización es tarea del logger del host. Para lo que la biblioteca sí almacena, véase [Leer los eventos de una organización](#reading-an-organizations-events).

## Eventos de organización {#organization-events}

Un host que debe mantener algo propio al día con las organizaciones (puestos, facturación, una caché de quién puede hacer qué) puede hacer que la biblioteca le avise de cada cambio. Cada cambio en una organización, en una de sus pertenencias o en uno de sus dominios se registra en el almacén propio del host y luego se entrega a un receptor (sink) que el host registra, sea cual sea el origen del cambio: la API de administración, una invitación y su activación, la pertenencia automática, un inicio de sesión con alcance de organización, SCIM, la depuración de una cuenta eliminada o una llamada del host a `OrganizationOperations` o a los almacenes. Una nueva comprobación que solo anota cuándo se encontró o faltó un dominio por última vez no dispara ningún evento; una caducidad, y su levantamiento, son `organization.updated`.

**Los eventos están desactivados hasta que un host los activa.** Sin la llamada siguiente no se registra, decora ni despacha nada, no se crea ninguna tabla y las organizaciones se comportan como siempre.

### Activar los eventos {#turning-events-on}

Implemente `IOrganizationEventSink` (`Authagonal.Core.Services`) y regístrelo con `AddAuthagonalOrganizationEvents<TSink>`:

```csharp
public sealed class SeatSink(ISeatLedger seats) : IOrganizationEventSink
{
    public Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
        => seats.ApplyAsync(evt, ct);   // throw to have the event offered again
}

builder.Services.AddAuthagonal(builder.Configuration);
builder.Services.AddAuthagonalOrganizationEvents<SeatSink>(o =>
{
    o.RetryMaxDelay = TimeSpan.FromMinutes(1);
});
```

**El orden de las llamadas importa.** Llámelo después de `AddAuthagonal` (o `AddAuthagonalCore`) y después del registro del proveedor de almacenamiento. Decora los `IOrganizationStore` e `IOrganizationMembershipStore` registrados en ese momento (el último registro de cada uno, sea cual sea su duración), de modo que un almacén registrado después de la llamada no se captura. Si falta alguno de los dos almacenes lanza `InvalidOperationException` con este orden, y también la lanza si se llama dos veces. Registra el receptor con ámbito (scoped; un ámbito nuevo por pasada de despacho), las `OrganizationEventOptions` configuradas como singleton (su presencia es la forma en que la ruta de eventos y los demás componentes saben que los eventos están activados), el despachador como servicio en segundo plano y un `IOrganizationEventStore` en memoria solo cuando el proveedor de almacenamiento no ha registrado ninguno; el almacén en memoria pierde sus eventos con el proceso, así que use un proveedor que los conserve (véase [Dónde se almacenan los eventos](#where-events-are-stored)).

**Sus almacenes de organizaciones deben funcionar fuera de una solicitud.** Los eventos son para un host cuyos almacenes de organizaciones resuelven los mismos datos fuera de una solicitud. El despachador los resuelve en un ámbito en segundo plano sin solicitud, así que unos almacenes que eligen su inquilino a partir de la solicitud actual harían que las entradas se resolvieran contra el inquilino equivocado, o contra ninguno.

`OrganizationEventOptions` tiene cinco ajustes, todos `TimeSpan` y todos positivos, y `RetryMaxDelay` no puede ser menor que `RetryInitialDelay`:

| Ajuste | Valor predeterminado | Significado |
|---|---|---|
| `PendingTimeout` | 30 segundos | Cuánta antigüedad debe tener una escritura anunciada pero nunca confirmada para que el despachador la resuelva a partir del estado actual del almacén |
| `PollInterval` | 2 segundos | Cada cuánto busca trabajo el despachador |
| `RetryInitialDelay` | 1 segundo | La espera antes de volver a ofrecer un evento en el que el receptor lanzó una excepción; cada nuevo fallo del mismo evento la duplica |
| `RetryMaxDelay` | 5 minutos | La espera más larga entre intentos con un evento |
| `Retention` | 30 días | Cuánto se conserva un evento entregado, contado desde su `OccurredAt`, antes de depurarlo; como mínimo 1 hora |

`PollInterval` puede ser como máximo de 1 día y los otros cuatro como máximo de 36500 días; el registro rechaza un valor mayor, y una `Retention` de menos de 1 hora.

### El evento {#the-event}

`OrganizationEvent` (`Authagonal.Core.Models`) lleva:

| Propiedad | Significado |
|---|---|
| `Id` | Único, e igual en cada reentrega del mismo evento |
| `Type` | Uno de los diez tipos siguientes (las constantes de `OrganizationEventTypes`) |
| `OrganizationId` | La organización a la que pertenece el cambio. Siempre establecido |
| `Version` | La versión del sujeto tras el cambio: estrictamente creciente por sujeto, se permiten huecos. Una [restauración](backup-restore) la hace retroceder |
| `OccurredAt` | Cuándo se leyó del almacén, tras la escritura, el estado que lleva el evento |
| `Organization` | Los campos de la organización, en los eventos `organization.*` y `organization.domain.*` |
| `Membership` | `UserId`, `Status`, `Roles` y `GroupRoles`, en los eventos `organization.member.*`. `EffectiveRoles()` da los roles que cuentan |
| `Domain` | `Domain` y `VerifiedAt`, en los eventos `organization.domain.*` |

Un **sujeto** es una organización (por su id) o una pertenencia (por id de organización e id de usuario). Las versiones se cuentan por sujeto: los eventos de la organización comparten un contador, y los de cada miembro, otro.

| `Type` | Se dispara cuando | Lleva |
|---|---|---|
| `organization.created` | se crea una organización | `Organization` tras el cambio |
| `organization.updated` | cambia un campo de la organización, se añade un dominio o cambian los campos de un dominio (incluido un `VerifiedAt` anulado o re-sellado) | `Organization` tras el cambio |
| `organization.deleted` | se elimina una organización | `Organization` tal como era |
| `organization.member.invited` | una pertenencia pasa a `invited` (desde inexistente, `active` o `suspended`) | `Membership` tras el cambio |
| `organization.member.joined` | una pertenencia pasa a `active` (desde inexistente, `invited` o `suspended`) | `Membership` tras el cambio |
| `organization.member.suspended` | una pertenencia pasa a `suspended` | `Membership` tras el cambio |
| `organization.member.removed` | se elimina una pertenencia, o un directorio la marca como `removed` | `Membership` tal como era antes de la eliminación |
| `organization.member.roles_changed` | cambia el conjunto de roles que cuentan (`EffectiveRoles()`) y no el estado | `Membership` tras el cambio |
| `organization.domain.verified` | `VerifiedAt` de un dominio pasa de null a tener valor, o se añade un dominio ya verificado (también se dispara `organization.updated`) | `Organization` tras el cambio y `Domain` verificado |
| `organization.domain.removed` | se quita un dominio de la organización | `Organization` tras el cambio y `Domain` tal como era (no hay estado posterior) |

Estos son los tipos de evento. No son las acciones de auditoría: `organization.domain_verified` es la fila de auditoría que escribe la verificación de un dominio, y `organization.domain.verified` es el evento.

El tipo que dispara un cambio se decide a partir del estado antes y después de una escritura en el almacén. Un cambio de estado que también cambia los roles dispara únicamente el evento de estado, que lleva los roles nuevos. Una escritura que no cambia nada no dispara nada. La excepción: cuando otra instancia escribe la misma organización o pertenencia mientras una escritura está en curso, esa escritura dispara un evento con el estado almacenado aunque ella misma no haya cambiado nada, para que el evento de la otra instancia no quede como última palabra. Una escritura en una organización puede disparar `organization.updated` junto con eventos de dominio; una escritura cuyos únicos cambios son verificaciones o eliminaciones de dominios (y `UpdatedAt`) dispara solo esos eventos de dominio; una escritura que solo cambia `UpdatedAt` no dispara nada. Los dominios se emparejan por nombre, y `CreatedAt` y `UpdatedAt` son datos de contabilidad que la comparación ignora.

### Garantías de entrega {#delivery-guarantees}

- **Registrado antes de la entrega.** El evento se escribe en el almacén de eventos antes de que el receptor sepa de él, y solo se entrega cuando el cambio en sí está almacenado. Una escritura que falla, o cuyo proceso muere a medias, no produce ningún evento salvo que el estado almacenado haya cambiado: pasado `PendingTimeout`, el despachador compara el estado actual de la organización o de la pertenencia con su estado antes de la escritura y registra un evento si difieren.
- **Al menos una vez.** Un evento se marca como entregado solo cuando `DeliverAsync` regresa. Un receptor que lanza una excepción recibe el mismo evento otra vez tras una espera (`RetryInitialDelay`, que se duplica hasta `RetryMaxDelay`), y los eventos posteriores esperan detrás. Ninguno se omite, así que ninguno se pierde; el almacén conserva un evento entregado durante `Retention`.
- **En el orden de confirmación.** Los eventos se entregan de uno en uno en el orden en que se confirmaron en el almacén, por un único despachador. Con la agrupación en clúster configurada, solo despacha el líder. Sin ella despacha cada instancia, lo que puede entregar un evento dos veces y nunca perder uno.
- **Posiblemente entregado dos veces.** Una caída después de que el receptor aceptó un evento y antes de marcarlo como entregado, una conmutación por error o una segunda instancia lo entregan de nuevo, con el mismo `Id`.

Las escrituras de escritores concurrentes sobre un sujeto reciben versiones crecientes, y la versión más alta lleva el estado almacenado más reciente, sea cual sea el evento que llegue antes a un consumidor.

### Aplicar los eventos en un consumidor {#applying-events-in-a-consumer}

Trate `DeliverAsync` como idempotente. Omita un evento cuyo `Id` ya haya aplicado, y conserve para cada sujeto el estado de la `Version` más alta aplicada; un evento con una versión menor o igual para el mismo sujeto es un estado más antiguo y no cambia nada. Así el consumidor queda en el estado más reciente tanto si un evento llega dos veces como si llega desordenado. Las versiones pueden saltarse números y solo crecen hasta que se restaura una copia de seguridad, así que nunca espere a una que falte.

**Una restauración hace retroceder las versiones.** Restaurar una copia de seguridad devuelve las versiones, junto con el resto de los datos, a las que había cuando se hizo, así que los cambios posteriores se numeran desde ahí y pueden ser iguales o inferiores a la versión más alta que usted guarda. Tras una restauración, descarte sus marcas de versión aplicada y vuelva a leer el estado actual de las organizaciones y los miembros antes de aplicar más eventos.

```csharp
public async Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
{
    var subject = evt.Membership is { } m ? $"{evt.OrganizationId}/{m.UserId}" : evt.OrganizationId;
    if (!await ledger.TryAdvanceAsync(subject, evt.Version, ct)) return;   // already applied, or older

    switch (evt.Type)
    {
        case OrganizationEventTypes.MemberRemoved:
            await seats.ReleaseAsync(evt.OrganizationId, evt.Membership!.UserId, ct); break;
        case OrganizationEventTypes.MemberJoined:
        case OrganizationEventTypes.MemberRolesChanged:
            await seats.SetRolesAsync(evt.OrganizationId, evt.Membership!.UserId, evt.Membership.EffectiveRoles(), ct); break;
        // ...
    }
}
```

`TryAdvanceAsync` es aquí un método propio del host: una única comparación e intercambio atómicos de la versión más alta aplicada del sujeto. Una eliminación o un borrado llevan el estado tal como era, así que aplíquelo como un borrado y recuerde su versión para que un evento más antiguo del sujeto que llegue después no lo resucite.

### Dónde se almacenan los eventos {#where-events-are-stored}

Cada proveedor guarda los eventos en su propio almacén, implementando `IOrganizationEventStore` (`Authagonal.Core.Stores`): Azure Table Storage en `Authagonal.AzureProvider`, DynamoDB en `Authagonal.AwsProvider`, y Postgres y SQLite en `Authagonal.SqlProvider`. El almacén guarda las entradas pendientes, un contador de versión por sujeto, los eventos confirmados con sus marcas de entrega y una secuencia de confirmación común a todo el almacén. El contador de versión se incrementa con una única escritura atómica (una actualización con comprobación de ETag en Azure, un `UpdateItem` con `ADD` en DynamoDB, una sola instrucción `UPDATE` en SQL), y confirmar un evento es idempotente por su `Id`.

**Sus tablas se crean solo cuando se activan los eventos.** Cada proveedor registra su almacén de eventos junto a sus almacenes de organizaciones, pero crea las tablas del almacén en su primer uso, que solo hacen los decoradores y el despachador. Un host que nunca llama a `AddAuthagonalOrganizationEvents` no obtiene ninguna tabla nueva, ningún decorador ni ningún servicio en segundo plano. Un host con un almacén propio implementa la interfaz y la registra como singleton antes de la llamada.

### Leer los eventos de una organización {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` responde con los eventos registrados de una organización, del más reciente al más antiguo (el orden inverso al de su confirmación, sin ordenar nunca por `OccurredAt` ni por `Version`), como `{ "items": [...], "nextCursor": "..." }`, paginados como [Listar miembros](admin-api#list-members) y con la misma autorización de administración. Responde `404` cuando los eventos no están activados. Véase [API de administración](admin-api#list-organization-events). El `404` cuando los eventos no están activados lleva el error `organization_events_not_enabled`. Los eventos de una organización eliminada siguen siendo legibles, los más recientes primero, hasta que se depuran; `organization_not_found` solo se devuelve para un id sin organización, sin cursor y sin eventos.

## Roles con alcance de organización {#organization-scoped-roles}

`OrganizationMembership.Roles` contiene los roles que tiene un usuario **dentro** de esa organización. Los nombres proceden del catálogo de roles existente del inquilino: un ISV declara "Auditor" una vez, y cada empresa cliente lo concede a su propia gente.

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` contiene los que dan los [grupos SCIM](scim#groups) de la organización. Se guarda aparte, para que guardar `Roles` nunca haga permanente el rol de un grupo. `EffectiveRoles()` es la suma de los dos, y es lo que cuenta allí donde esta sección habla de roles.

Se unen en el claim `roles` junto con los roles asignados directamente al usuario y los que conceda la pertenencia a grupos SCIM, bajo el mismo control del ámbito `roles`. Un servidor de recursos no necesita saber si un rol se concedió para todo el inquilino o por organización, pero **sí** tiene que leer `org_id` junto con `roles`, porque el mismo nombre de rol significa ahora "en esta organización".

Cuatro reglas lo delimitan:

- **Solo una organización seleccionada explícitamente aporta roles**: una designada por el parámetro `organization` o por una restricción de cliente con una sola entrada. Una organización heredada de `AuthUser.OrganizationId` no aporta ninguno, la misma asimetría que tiene la barrera de pertenencia.
- **Solo aporta una pertenencia `active`.** Un miembro invitado que no ha aceptado o un miembro suspendido no concede nada, exactamente igual que no autoriza nada.
- **Los roles nunca cruzan organizaciones.** Se leen de la fila de pertenencia con la clave de la organización seleccionada, de modo que un rol que se tiene en una no puede llegar a un token emitido para otra.
- **Los prefijos reservados se eliminan.** Un rol que empieza por `tenant:` o `platform:` se descarta en la unión y se registra en el nivel Warning. Una fila de pertenencia son datos con alcance de la empresa cliente, así que una pertenencia capaz de conceder `tenant:admin` convertiría "puede gestionar mi propia organización" en "puede administrar el inquilino". Los roles asignados directamente y las asignaciones de grupo→rol de SCIM de todo el inquilino, que nunca leen los grupos de una organización, no se ven afectados: los escribe un operador a través de una superficie de administración autenticada, que es la autoridad que una fila de pertenencia no tiene.

Los roles se vuelven a leer de la fila de pertenencia en cada rotación de actualización, de modo que cambiarlos llega a una sesión activa en su siguiente actualización.

Los roles de todo el inquilino se **unen con** los de la organización, no se sustituyen por ellos: `tenant:admin` es autoridad del portal y se mantiene al seleccionar una organización.

### Member, Administrator y AccountOwner {#member-administrator-and-accountowner}

Una aplicación cuyas organizaciones tienen miembros corrientes, administradores y un propietario guarda esos roles aquí, sin un modelo de roles propio: los nombres de rol `Member`, `Administrator` y `AccountOwner` se escriben en `OrganizationMembership.Roles` como cualquier otro rol con alcance de organización, y llegan al claim `roles` de un miembro que inicia sesión para esa organización según las cuatro reglas anteriores.

```csharp
membership.Roles = ["AccountOwner"];
```

La biblioteca no da ningún significado propio a los tres nombres: no los comprueba, no los ordena ni deja que uno implique a otro, de modo que un miembro que deba tener a la vez `Administrator` y `AccountOwner` tiene ambos en la lista. Lo que permite cada uno lo decide el servidor de recursos. Un cambio de los roles de un miembro mediante la [API de administración](admin-api#update-member) (o cualquier otro escritor) dispara `organization.member.roles_changed` cuando los [eventos](#organization-events) están activados.

### Ámbitos restringidos por rol en la autorización {#role-gated-scopes-at-authorize}

Un ámbito con `Scope.AllowedRoles` solo se concede a un usuario que tenga uno de esos roles. En `/connect/authorize` el control se aplica a los roles que llevará en `roles` el token del código: los roles propios de la cuenta y, solo cuando hay una organización **seleccionada explícitamente** (el parámetro `organization`, una conexión SSO con alcance de organización o un cliente restringido a exactamente una organización; véase [Precedencia](#precedence)), los que concede una asignación de grupo SCIM más los de la pertenencia `active` a ella. Sin ninguna organización seleccionada, el control solo ve los roles propios de la cuenta. Un ámbito restringido a `Administrator` o `AccountOwner` se concede, por tanto, en la autorización a un miembro que lo tenga en la organización seleccionada, como ya ocurre en la actualización. Se aplican las mismas cuatro reglas: una organización heredada de `AuthUser.OrganizationId` no aporta ninguno, un miembro invitado o suspendido no aporta ninguno, una organización deshabilitada o que el cliente no puede usar no aporta ninguno, y un rol con prefijo reservado se elimina. La segunda regla tiene una excepción: una pertenencia ausente o `invited` de un usuario al que la [pertenencia automática](#verified-domains-and-automatic-membership) unirá en la resolución del sujeto cuenta los roles que llevará la fila ya unida (ninguno si la fila falta, los roles ofrecidos si estaba invitado), calculados en memoria y nunca escritos, de modo que la comprobación y el token no pueden discrepar.

La consulta solo lee. Se ejecuta únicamente cuando los roles propios de la cuenta ya cuestan un ámbito solicitado, de modo que un host cuyos ámbitos no nombran ningún rol de organización no lee nada más y no ve ninguna diferencia. Nunca escribe, rechaza ni lanza excepciones: la pertenencia automática y cada rechazo siguen donde estaban, en la resolución del sujeto. Un ámbito al que el usuario sigue sin tener derecho se descarta, o la solicitud se rechaza con `access_denied` si no sobrevive ningún ámbito solicitado. El [flujo de dispositivo](#device-flow) no tiene parámetro `organization` ni conexión SSO, pero un cliente de dispositivo restringido a exactamente una organización la selecciona (véase [Precedencia](#precedence)), de modo que en los dos controles del dispositivo (la pantalla de aprobación y la aprobación misma) a los roles de quien aprueba se suman, como en la autorización, los que concede una asignación de grupo SCIM y los de su pertenencia `active` a esa organización. Un cliente de dispositivo sin restricción, o con varias organizaciones, no selecciona ninguna y sus controles ven solo los roles propios de la cuenta.

## Seleccionar una organización en una solicitud de autorización {#selecting-an-organization-on-an-authorization-request}

Envíe `organization` con el slug o el id de una organización:

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

El valor debe coincidir con `^[A-Za-z0-9._~-]{1,200}$` (el conjunto de caracteres no reservados de RFC 3986); cualquier otra cosa produce `invalid_request`. Cómo se resuelve depende de sus mayúsculas y minúsculas:

- **Cualquier carácter en mayúscula → se resuelve solo como id, de forma exacta.** Los slugs solo admiten minúsculas, así que ese valor no puede ser uno. Pasarlo a minúsculas y consultar de todos modos el índice de slugs equivaldría a preguntar "¿es el slug de alguna organización la forma en minúsculas de este id?", y si lo fuera, a quien nombra un id se le entregaría otra empresa cliente.
- **Todo en minúsculas → primero como slug y después como id.** Podría ser cualquiera de los dos, y lo que suele enviar una parte de confianza es un slug. No hay ambigüedad porque un almacén no permite que un id y un slug compartan un valor.

`org_slug` y `org_id` se aceptan como alias: ambos se usan en otros proveedores, y que el servidor ignore sin aviso el que no eligió es peor que aceptar los dos. Enviar dos que designen organizaciones *diferentes* se rechaza con `invalid_request`: la solicitud significa dos cosas y, eligiera el servidor la que eligiera, a la parte de confianza se le habría comunicado la otra. Repetir cualquiera de los tres se rechaza por el mismo motivo que `redirect_uri`.

El parámetro sobrevive al viaje de ida y vuelta por la interfaz de inicio de sesión, porque toda la URL de autorización viaja como `returnUrl`. También funciona con [Solicitudes de autorización enviadas (PAR)](par) sin trabajo adicional: el endpoint PAR almacena todos los campos que recibe, y `/connect/authorize` lee la carga enviada en lugar de la cadena de consulta.

### Precedencia {#precedence}

La organización se resuelve en este orden:

1. **En una actualización, la organización para la que se emitió la concesión.**
2. **La organización para la que una [conexión de SSO limitada a una organización](self-service-sso#organisation-scoped-connections) autenticó esta sesión.** La única fuente aquí que se ha *demostrado* en lugar de afirmarla quien llama: el usuario inició sesión en un IdP que pertenece exactamente a una organización. Una solicitud que nombre otra se rechaza con `access_denied` en lugar de emitirse sin aviso para la otra.
3. **El parámetro `organization`.**
4. **`OAuthClient.RestrictedToOrganizationIds`, cuando tiene exactamente una entrada.** Una aplicación por empresa cliente nombra su organización una sola vez, en el registro, y su parte de confianza nunca envía ningún parámetro. Esta es la forma que quieren la mayoría de los productos con una instancia por empresa cliente.
5. **`AuthUser.OrganizationId`**: la organización almacenada en la propia cuenta.

Las reglas 1-4 son selecciones *explícitas* y deben cumplir la pertenencia. La regla 5 no exige una pertenencia: el propio registro de la cuenta es la afirmación de pertenencia, y exigir una segunda dejaría fuera a todos los usuarios preexistentes en el momento en que se creara la organización correspondiente. Una pertenencia `suspended` o `removed` prevalece sobre el registro; una `invited` no, de modo que un `OrganizationId` de la cuenta que ninguna eliminación haya borrado sigue valiendo para quien además está invitado. Un miembro `suspended` o `removed` no hereda nada de `AuthUser.OrganizationId` (el token no lleva `org_id`), y eliminar una pertenencia, mediante la API de administración u `OrganizationOperations`, también borra el `OrganizationId` de la cuenta cuando nombra esa organización, ya que una fila borrada no se puede distinguir de una que nunca existió. Un host que borre filas de pertenencia directamente mediante `IOrganizationMembershipStore` tiene que borrar el campo él mismo.

Al eliminar a un miembro se anota en la cuenta lo que la eliminación quitó. El `OrganizationId` se restituye cuando la pertenencia de la persona vuelve a estar `active` (añadida mediante la API de miembros o el directorio de la organización, activada allí, unida por un dominio verificado o por un inicio de sesión a través de la conexión propia de la organización, o al aceptar una invitación), salvo que desde entonces se haya asignado otro a la cuenta. Si se la vuelve a añadir como `invited` o `suspended`, el campo queda vacío y la anotación se conserva hasta entonces. Una suspensión solo cuenta para la organización en la que está: cuando un valor heredado nombra dos organizaciones, una pertenencia activa en una de ellas permite que la cuenta siga llevándolo, y eliminar a la persona de la otra lo deja en su sitio. Cuando la adición y la eliminación de una misma persona se ejecutan a la vez, el campo sigue a la pertenencia que quede: si no queda ninguna, la cuenta no conserva la organización. Un valor heredado que nombraba dos organizaciones, y que la eliminación de ambas quitó, se restituye al volver a añadir a la persona a cualquiera de ellas.

Las anotaciones son atributos personalizados de la cuenta. Esta las conserva para las 20 organizaciones de las que la persona fue eliminada más recientemente. Para una más antigua, volver a añadir a la persona no restaura nada y la creación por parte de su directorio es `409`. Lo mismo ocurre cuando los atributos personalizados de la cuenta no dejan sitio para una anotación (más de 32 500 caracteres como JSON tal como se guarda, contando los caracteres no ASCII como las secuencias de escape de seis caracteres con que se escriben; más de 24 000 en Azure Table con un cifrador de campos): la eliminación sigue adelante sin ella y se registra una advertencia, aun así vacía `OrganizationId`, y volver a añadir a la persona no lo restaura. Cuando el valor que quitó la eliminación ya no nombra la organización, como cuando una vinculada a un valor heredado por su nombre para mostrar ha cambiado de nombre desde entonces, la cuenta recibe en su lugar el id de la organización.

Una aplicación de [aprovisionamiento](provisioning) que devuelve una organización la está asignando. Una cuenta sin `OrganizationId` toma la que devuelve una aplicación, y a una aplicación que aún no ha aprovisionado al usuario se le sigue preguntando más tarde, por ejemplo cuando se autoriza por primera vez un cliente que la requiere. Así que una aplicación que siga devolviendo la organización para un miembro eliminado vuelve a poner la etiqueta: elimine al miembro también allí.

Antes de que nadie se haya autenticado (descubrimiento del dominio de origen, la lista de proveedores de la página de inicio de sesión, `/sso-check`), no hay usuario ni concesión, por lo que las reglas 3 y 4 y, después, `ITenantContext.OrganizationId` se resuelven por sí solas. Consulte [Conexiones limitadas a una organización](self-service-sso#organisation-scoped-connections).

## Restringir un cliente a una organización {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

Cada entrada debe coincidir con la forma de id de organización `^[A-Za-z0-9._~-]{1,200}$`; la API de administración responde `400 invalid_request` ante una entrada vacía o mal formada, porque una restricción que lista un id que ningún parámetro `organization` puede enviar no coincide con nada, y una restricción que no coincide con nada rechaza todas las solicitudes. Una lista `null` se normaliza a vacía.

Vacía (lo que tienen todos los clientes existentes) significa sin restricción. Una solicitud cuya organización no está en la lista se rechaza con `access_denied`. Una lista de un elemento también selecciona, según la regla 4 anterior. Una lista de varios restringe pero no selecciona: la solicitud debe seguir nombrando una, o se rechaza con `account_selection_required`.

## Organizaciones en la página de inicio de sesión {#organizations-on-the-login-page}

Antes de que nadie haya iniciado sesión no hay usuario, así que la página de inicio de sesión debe averiguar a partir de la propia solicitud para qué organización es. `PreAuthOrganizationResolver` lo hace para la página de inicio de sesión en el orden siguiente; gana la primera regla que nombra una organización.

1. **Una fijación de host autoritativa.** El host ha fijado el dominio de la solicitud a una organización y ha marcado la fijación como autoritativa (véase [Fijar un host a una organización](#pinning-a-host-to-an-organization)). Una fijación que no nombra ninguna organización existente (una eliminada) no cuenta como fijación: la resolución continúa. La página de inicio de sesión lo hace en silencio; solo la aplicación de la restricción en `/connect/authorize` y `/connect/par` registra una advertencia.
2. **`organization` solo en `/accept-invite`.**
3. **La organización de la solicitud de autorización**: `organization`, `org_slug` u `org_id` en la consulta de `returnUrl`, o dentro de la solicitud enviada por push que nombra su `request_uri`; en ese caso, los parámetros y el cliente de esa solicitud sustituyen a los externos.
4. **La única entrada de `RestrictedToOrganizationIds` de un cliente habilitado.**
5. **Una fijación no autoritativa**, en último lugar.

Cada nombre se resuelve primero como slug y después como id, como en [Seleccionar una organización en una solicitud de autorización](#selecting-an-organization-on-an-authorization-request). Esta resolución no comprueba si la organización está habilitada, por lo que la página de inicio de sesión de una organización deshabilitada sigue mostrando su personalización de marca; el endpoint de autorización sigue rechazándola. Cualquier fallo se resuelve como ninguna organización, nunca como una página de error.

### Fijar un host a una organización {#pinning-a-host-to-an-organization}

Un host marca como autoritativa la organización que ha resuelto para una solicitud devolviendo `true` en `ITenantContext.OrganizationIdIsAuthoritative`, un miembro de interfaz con implementación predeterminada que vale `false`. Una fijación es autoritativa solo cuando eso es `true` y `OrganizationId` no está vacío. Un host que no establece ninguno de los dos se comporta como siempre: la fijación queda en último lugar, como la regla 5 anterior.

El servidor independiente no necesita código. Asigne cada nombre de host a un **id** de organización (no a un slug) en `Organizations:PinnedHosts`:

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

o, sin archivo:

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

El host se compara sin distinguir mayúsculas de minúsculas con el nombre de host de la solicitud, y el puerto se ignora. Una entrada coincidente establece `OrganizationId` y la hace autoritativa; sin entrada, o sin sección, no cambia nada. Un id que no nombra ninguna organización es una fijación colgante y se trata como se ha descrito.

### Qué impone una fijación autoritativa {#what-an-authoritative-pin-enforces}

Bajo una fijación autoritativa, `/connect/authorize` y `POST /connect/par` (y ningún otro endpoint) quedan limitados a la organización fijada:

- A una solicitud que no nombra ninguna organización (`organization`, `org_slug` u `org_id`) se le añade `organization=<id fijado>`: a la consulta o, en PAR, al cuerpo del formulario. En una solicitud de autorización que lleva `request_uri`, el ancla se aplica a los parámetros de la solicitud almacenada que nombra: si no nombra ninguna organización, se reanuda con la fijada, y si nombra cualquier otra, se rechaza como se indica más abajo. Estos nombres de parámetro se comparan sin distinguir mayúsculas de minúsculas.
- Una solicitud que nombra la organización fijada, por slug o por id, pasa.
- Una solicitud que nombra cualquier otra organización, o una que no existe, se rechaza y nunca se redirige:

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- PAR solo se lee cuando su cuerpo es `application/x-www-form-urlencoded`; cualquier otro cuerpo se rechaza. Una longitud declarada superior a 32 KiB se deja al endpoint, que responde 413; un cuerpo sin longitud declarada se lee hasta 32 KiB y se rechaza si la supera. El cuerpo se restaura tras leerlo.

Los rechazos que los endpoints ya hacían una vez elegida la organización (sin pertenencia, una restricción de cliente, una organización deshabilitada) no cambian.

### Personalización de marca de la organización {#organization-branding}

`OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)` combina campo a campo `Organization.BrandingJson` sobre la personalización de marca que hay debajo. En una página de inicio de sesión es la del inquilino, con el [conjunto de marca](branding#branding-sets) del cliente encima cuando la página tiene uno. Devuelve un nuevo `JsonObject` y no modifica su entrada. Las reglas:

- Una clave nula o ausente hereda el valor de debajo.
- Las claves desconocidas se ignoran. Las claves se comparan sin distinguir mayúsculas de minúsculas.
- Un valor del tipo JSON equivocado para su clave conserva el valor de debajo solo para esa clave.
- `languages` sustituye la lista de debajo; no se combina.
- Un `BrandingJson` mal formado, o que no es un objeto JSON, no cambia nada.
- Una organización no puede establecer `showRegistration`; conserva siempre el valor de debajo.

Las claves que una organización puede establecer son las opciones de personalización de la aplicación de inicio de sesión (véase [Personalización de marca](branding)) y los cinco colores de correo (`emailBg`, `emailHeaderColor`, `emailCardBg`, `emailFooterColor`, `emailLogoBg`).

### La carga de arranque del inicio de sesión {#the-login-boot-payload}

`LoginBootPayloadBuilder` hace una resolución para la página de inicio de sesión y devuelve `{ branding, providers, organization }`: la personalización de marca combinada (la del inquilino, después el [conjunto de marca](branding#branding-sets) del cliente y después la de la organización), la lista de proveedores de esa organización y `organization` como `{ id, slug, name }` o `null`. `MapAuthagonalLoginFallback()` sirve el `index.html` de la aplicación de inicio de sesión con esa carga incorporada como `<script type="application/json" id="authagonal-boot">` justo antes de `</head>`; el servidor independiente la invoca. Véase [Personalización de marca](branding#organisation-name).

## Los claims {#the-claims}

Tanto en el token de ID como en el token de acceso:

| Claim | Valor | Ámbito |
|---|---|---|
| `org_id` | `Organization.Id` | ninguno; siempre presente cuando el sujeto tiene una organización |
| `org_slug` | `Organization.Slug` | ninguno; siempre presente cuando la organización es un registro real |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` y `org_slug` no dependen de ningún ámbito, deliberadamente.** Son contexto de autorización, no datos de perfil: indican para qué empresa cliente puede actuar el token, que es lo primero que comprueba un servidor de recursos con varias empresas clientes, antes de haber decidido si le interesa un nombre, y a menudo con un token que no solicitó ningún perfil. Con un control por `profile`, un cliente solo de API que pedía únicamente `openid` recibía un token sin ninguna organización, lo que se lee como "no pertenece a nadie": el servidor de recursos o bien rechaza a quien llama legítimamente, o bien trata el token como sin alcance y sirve con él los datos de todas las empresas clientes. El segundo fallo es silencioso, y es el que importa.

Emitirlos sin control no revela nada que el cliente no hubiera establecido ya: eligió la organización, o está restringido a una. `org_name` mantiene el control por `profile` porque es presentación, y nada debería autorizarse en función de él.

Una cuenta sin organización no emite ninguno de los tres, de modo que un token que antes no llevaba claims de organización tampoco los lleva ahora.

Los tres están reservados: ni la lista `UserClaims` de ningún ámbito ni ningún atributo de usuario personalizado pueden producirlos ni sobrescribirlos. Esto importa sobre todo para `org_slug`, que es la clave estable que una parte de confianza compara con la instancia de la empresa cliente que atiende. Uno autoafirmado sería la respuesta a esa comparación.

Una cuenta que lleva un id de organización que no corresponde a ningún registro emite solo `org_id`. La ausencia de `org_slug` significa "no hay slug", nunca "se ha ocultado".

**Valide `org_id` en su aplicación:**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo, introspección e intercambio de tokens {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** responde `org_id`, `org_slug`, `org_name` y `roles` a partir del **token presentado**, no del registro del usuario. `org_id` y `org_slug` se devuelven siempre que el token los lleve y la organización siga siendo válida para la persona (véase [Actualización](#refresh)), sin control por ámbito, por el mismo motivo por el que no tienen control en el propio token; `org_name` necesita `profile`. Es la única fuente que puede acertar cuando un usuario puede pertenecer a varias organizaciones: la cuenta lleva un valor predeterminado, mientras que el token nombra la organización para la que se emitió realmente la concesión. Los campos de perfil (`email`, `name`, `phone_number`) siguen siendo en vivo: son los datos actuales del sujeto, que es para lo que sirve userinfo.

Así, volver a etiquetar una cuenta no cambia lo que userinfo dice sobre un token ya emitido, y a un usuario que ha iniciado sesión en la organización B nunca se le comunica `org_id` A desde el mismo servidor que puso B en su token de ID.

**`/connect/introspect`** incluye `org_id` y `org_slug` cuando el token los lleva y la organización sigue siendo válida para la persona. Un servidor de recursos que valida el JWT por sí mismo los lee del token; uno que, en cambio, usa la introspección obtiene ahora la misma respuesta.

**El intercambio de tokens de RFC 8693** traslada `org_id`, `org_slug` y `org_name` del token del sujeto al token intercambiado, y aplica sobre ellos el `RestrictedToOrganizationIds` del cliente **que realiza el intercambio**: un cliente registrado para atender a una empresa cliente no puede intercambiar el token de otra, ni puede intercambiar un token que no lleve ninguna organización. Como `org_id` no depende de ningún ámbito, esa comprobación también funciona con un token de servidor de recursos emitido sin el ámbito `profile`: con el control anterior, ese token parecía no atribuido, y a un cliente restringido se le rechazaba su propio tráfico. Un rechazo es `invalid_target`, en consonancia con los demás rechazos por política de destino en esa vía. Un intercambio es una proyección de una sesión existente, y una proyección que perdiera la organización en cuyo nombre actuaba quedaría sin atribuir en lugar de ser más restringida. El `ITokenExchangeSubjectTransformer` de un host puede volver a vincular deliberadamente el intercambio a otra organización (para eso sirven los intercambios vinculados a un contexto), pero tiene que hacerlo de forma explícita.

Una organización que el transformador vincula, es decir, una que pone en el sujeto y que difiere de la que el sujeto tenía cuando se le entregó al transformador, es decisión del host y no depende de que la organización sea válida para la persona, y el token intercambiado lo registra en el claim `org_bound_by_host`. `/connect/userinfo` y `/connect/introspect` comunican la organización de un token así tal como dice el token, sin la comprobación de pertenencia descrita arriba: también cuando la organización exige una pertenencia que la persona no tiene, y cuando el id no tiene registro de organización. **Poner fin a una organización vinculada es responsabilidad del host**: nada de lo que se haga con una pertenencia o con la organización la quita de las respuestas sobre un token ya emitido, que la nombra hasta que caduca o se revoca. Ningún atributo personalizado, claim de ámbito, atributo del transformador ni cliente puede poner ese claim en un token o quitarlo, y ninguno de los dos endpoints lo devuelve. No se establece cuando el transformador deja la organización como estaba. El transformador establece el slug y el nombre de la organización que vincula: un `org_slug` o un `org_name` que deje tal como se le entregó no figura en el token intercambiado. Eso se juzga por el valor, así que cuando la organización vinculada tiene exactamente el mismo nombre que la entregada, el token no lleva `org_name`. Los roles y los grupos quedan tal como se entregaron, incluidos los que se tenían en la organización de la que se desvincula, de modo que un transformador que vincula otra organización los establece él mismo. Un nuevo intercambio de un token así no arrastra el claim: la pertenencia se vuelve a leer, como para cualquier token del sujeto, de modo que una organización que no es válida para la persona se descarta ahí salvo que el transformador la vincule de nuevo.

Un intercambio da sobre la organización solo lo que daría en ese momento una renovación (refresh) del token del sujeto, por lo que la pertenencia se vuelve a leer. Cuando desde entonces la persona ha sido suspendida o eliminada de la organización, la organización ha sido desactivada o borrada, o esta exige pertenencia para los tokens y la persona ya no la tiene, el nuevo token no lleva `org_id`, `org_slug` ni `org_name`, y un cliente restringido a organizaciones es rechazado con `invalid_target`. Los roles y grupos que la cuenta ya no tiene se omiten, igual que un scope abierto solo a un rol que ya no tiene; una petición que nombra un scope así se rechaza con `invalid_scope`. La comprobación es `IOidcSubjectResolver.ResolveExchangeStandingAsync`: el resolver del almacén de usuarios de la biblioteca la implementa, y un host con un resolver propio la implementa también, o sus intercambios copian estos claims del token del sujeto sin comprobarlos.

## Actualización {#refresh}

La organización para la que se emitió una concesión se traslada a través de cada rotación de actualización, y se vuelve a comprobar en cada una. Por lo tanto, tres cosas surten efecto en la siguiente rotación en lugar de esperar a que termine la duración de la actualización:

- eliminar o suspender una pertenencia,
- deshabilitar una organización (`Enabled = false`),
- reducir el `RestrictedToOrganizationIds` de un cliente.

**Cada una rechaza la actualización; ninguna revoca la concesión.** El token de actualización presentado no se consume y la familia se mantiene intacta, de modo que la cadena sigue siendo rechazable mientras se mantenga la condición y se reanuda en cuanto deja de cumplirse: restaurar una pertenencia, o volver a habilitar una organización, recupera la sesión sin un nuevo inicio de sesión. La concesión sigue caducando según su propia duración absoluta. Es el mismo comportamiento que con un usuario desactivado, cuyas actualizaciones se rechazan mientras `IsActive` es false.

La primera de las tres tiene una excepción. Una organización con [`RequireMembershipForTokens`](#turning-the-membership-gate-off) desactivado no rechaza nada por una pertenencia: cuando se seleccionó explícitamente, los nuevos tokens y las actualizaciones siguen nombrándola para una persona que desde entonces ha sido suspendida o eliminada, sin los roles de la pertenencia. `/connect/userinfo` y `/connect/introspect` la omiten mientras conste una fila `suspended` o `removed`; tras una eliminación que borró la fila, siguen comunicándola.

Para terminar de verdad una sesión, revoque la concesión: `POST /connect/revocation` con el token de actualización, o `GrantRevocation` en el lado del host. Deshabilitar una organización es un control, no una revocación.

Una concesión que simplemente heredó la organización de la cuenta se vuelve a derivar en cada rotación, de modo que volver a etiquetar una cuenta sigue surtiendo efecto. Lo mismo ocurre con una suspensión o eliminación: la actualización tiene éxito y los nuevos tokens no llevan `org_id`. Un cliente restringido a dos o más organizaciones es la excepción: sin ninguna organización que deducir, no hay con qué elegir entre ellas, y la actualización se rechaza con `400 invalid_grant` mientras dure esa situación.

Una suspensión o eliminación no cambia los tokens de acceso ya emitidos: un servidor de recursos que comprueba un token por sí mismo lee de él `org_id` hasta que caduca. `/connect/userinfo` y `/connect/introspect` vuelven a leer la pertenencia, como hace el intercambio de tokens, y omiten `org_id`, `org_slug` y `org_name` en cuanto la organización deja de ser válida para la persona, salvo que el host la haya [vinculado en un intercambio de tokens](#userinfo-introspection-and-token-exchange). El token sigue siendo válido para la persona. Si la cuenta ha sido eliminada, userinfo rechaza el token, y la introspección sigue comunicándolo como activo pero omite `org_id` y `org_slug` en las mismas condiciones. Si su host tiene su propio `IOidcSubjectResolver`, implemente en él `ResolveExchangeStandingAsync`. Sin ese método, userinfo y la introspección comunican la organización que figura en el token, incluso después de que la persona haya sido suspendida en ella o retirada de ella.

**Cambiar de organización es una nueva solicitud de autorización**, no una actualización. Envíe de nuevo `/connect/authorize` con otro `organization`; la sesión existente se reutiliza, por lo que no hay un segundo inicio de sesión, y comienza una nueva concesión. No espere que el endpoint de actualización cambie de organización: no tiene agente de usuario ni consentimiento, y la concesión registra los ámbitos aprobados para la organización para la que se emitió.

## Desactivar la barrera de pertenencia {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

Activada por defecto. Desactívela en un despliegue que use las organizaciones para la personalización de marca y el enrutamiento y no para el acceso: cualquiera que pueda nombrar la organización recibe entonces un token para ella. Una organización cuya pertenencia es meramente indicativa no es un límite; tome esa decisión de forma deliberada.

## Rechazar una emisión desde un hook del host {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` se dispara inmediatamente antes de que las concesiones `authorization_code`, `refresh_token` y `device_code` emitan nada, con el sujeto resuelto:

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

Lanzar una excepción rechaza la emisión con `access_denied` y el mensaje de la excepción como `error_description`; lanzar en su lugar una `ProtocolTokenException` permite indicar su propio error OAuth. En la vía de actualización, el control se ejecuta **antes** de la rotación, de modo que un rechazo deja sin consumir el token de actualización presentado y la familia intacta: "ahora no" no es "termine esta sesión".

Es un miembro de interfaz predeterminado, por lo que un `IAuthHook` existente que no lo sobrescriba no se ve afectado. Las dos emisiones agénticas (`client_credentials` e intercambio de tokens, cada una con un perfil de agente) lo disparan exactamente igual que antes.

## Rechazos {#refusals}

| Condición | Error |
|---|---|
| Dos selectores que designan organizaciones diferentes | `invalid_request` |
| Cualquier selector repetido | `invalid_request` (se entrega directamente, no se refleja a `redirect_uri`) |
| La organización designada no existe | `access_denied` |
| La organización está deshabilitada | `access_denied` |
| El cliente no está permitido para esta organización | `access_denied` |
| El usuario no es miembro activo (selección explícita) | `access_denied` |
| El cliente atiende a varias organizaciones y la solicitud no nombró ninguna | `account_selection_required` |

## Flujo de dispositivo {#device-flow}

La concesión de dispositivo no tiene una solicitud de autorización que pueda llevar un parámetro, así que recurre a la restricción del cliente y, después, al valor predeterminado de la cuenta. Un cliente de dispositivo que deba quedar fijado a una organización debe registrarse con un `RestrictedToOrganizationIds` de una sola entrada.

## Actualizar un despliegue existente {#upgrading-an-existing-deployment}

Nada cambia hasta que existe una organización. Sin registros:

- ninguna solicitud puede seleccionar una organización,
- no interviene ninguna barrera de pertenencia,
- una cuenta que lleva un `OrganizationId` heredado sigue emitiendo `org_id` a partir del registro de usuario, exactamente igual que antes,
- un token para un usuario sin organización no lleva ninguno de los tres claims,
- los ámbitos restringidos por rol se filtran en la autorización únicamente con los roles propios de la cuenta, como antes,
- no se registra ni se entrega ningún evento de organización, y no existe ninguna tabla para ellos, hasta que un host llama a `AddAuthagonalOrganizationEvents`.

Una pertenencia eliminada por una versión anterior dejaba en su sitio el `OrganizationId` de la cuenta, y una cuenta así no se puede distinguir de una que nunca tuvo una pertenencia. Para que deje de llevar esa organización, vuelva a añadir la pertenencia como `suspended`.

Una vez que cree organizaciones, conceda las pertenencias **antes** de apuntar un cliente o una parte de confianza a una de ellas: una selección explícita exige una pertenencia activa, y se rechazará a una empresa cliente cuyos usuarios tengan registros pero no pertenencias.

Las reglas de inicio de sesión y los dominios de registro están desactivados hasta que se configuran. Sin ellos, cada inicio de sesión, registro y restablecimiento de contraseña responde como antes, la declaración `sign_in_method` de la sesión no cambia ningún token, y una organización o conexión guardada antes se lee sin regla y sin dominios de registro.

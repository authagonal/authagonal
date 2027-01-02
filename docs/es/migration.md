---
layout: default
title: Migración
locale: es
---

# Migración desde Duende IdentityServer

El paquete `Authagonal.Migration` realiza una migración única desde Duende IdentityServer + SQL
Server a los almacenes de Authagonal. El mismo motor está disponible de dos maneras:

- **Ejecutor alojado** (recomendado): un servicio en segundo plano dentro de su host de Authagonal que ejecuta la
  migración una vez durante el despliegue, condicionado al liderazgo del clúster, sin bloquear el arranque.
- **CLI**: `tools/Authagonal.Migration.Cli`, para ejecuciones locales o sin conexión contra un destino de Table Storage.

SqlClient solo reside en este paquete, de modo que los hosts que no migran nunca lo heredan.

## Antes de actualizar: termine una migración inacabada {#before-you-upgrade-finish-an-unfinished-migration}

**Si una ejecución de migración de una versión o compilación anterior se detuvo, o falló antes de que terminara su pasada de MFA, termine la migración con la [CLI](#cli) de esta versión antes de que el servidor actualizado acepte inicios de sesión.**

- **Por qué.** Los usuarios que escribió esa ejecución pueden tener MFA activado y ningún factor todavía. Hasta que una pasada de MFA tenga éxito, el servidor actualizado ofrece a ese usuario una configuración nueva tras su contraseña. Cuando la completa, el autenticador del origen ya no se importa nunca.
- **El ejecutor alojado no puede hacerlo.** Se ejecuta en segundo plano en un servidor que ya está escuchando (de forma predeterminada arranca 30 segundos después). Manténgalo desactivado mientras se ejecuta la CLI.
- **¿Le afecta?** Sí, si el informe de su última ejecución real tiene un error `Mfa:`, o si esa ejecución nunca terminó. Para comprobarlo, ejecute la CLI de esta versión con `--DryRun true`: `MfaCredentialsCreated` por encima de `0` significa que aún quedan factores por copiar (también cuentan los de usuarios que aún no están en el destino). Además nombra, en una advertencia, a quien ya tenga un factor propio en lugar del del origen.

Ejecute la CLI hasta que termine con `0`. Si la CLI no puede escribir en su destino, porque cifra datos personales o no es Azure Table Storage, mantenga los inicios de sesión lejos del servidor actualizado hasta que el ejecutor alojado haya terminado sin errores. Dé al ejecutor un nuevo `Migration:Version`: una versión anterior a v0.22.0 podía marcar una ejecución como completada aunque una pasada hubiera fallado, y el ejecutor omite una versión completada. Sea cual sea su destino, guarda ese marcador en Azure Table Storage, así que necesita `Storage:ConnectionString` o `Storage:TableServiceUri`. En un host SQL o DynamoDB que registra su proveedor antes de `AddAuthagonal`, como muestra [Instalación](installation), cualquiera de esos dos ajustes en la configuración del servidor traslada además su anillo de claves de Data Protection a Azure Blob Storage, de modo que se cierra la sesión de quienes ya la tienen iniciada; si su servidor no funciona hoy con ninguno, déselo solo a `AddAuthagonalDuendeMigration`, en un `IConfiguration` propio que contenga también la sección `Migration`, y el anillo de claves se queda donde está.

## Ejecutor alojado {#hosted-runner}

Añádalo después de `AddAuthagonal` (depende de los almacenes, del proveedor de secretos y del liderazgo del clúster):

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

La segunda llamada `Map` es obligatoria e independiente: este paquete hace referencia a `Authagonal.Server`, así que
`MapAuthagonalEndpoints` no puede alcanzarlo. Sin ella, `GET /admin/migration/status` responde 404,
algo indistinguible de que la política `IdentityAdmin` le deniegue el acceso, y la ejecución registra una advertencia
al arrancar que lo indica.

Configúrelo mediante la sección `Migration`:

```json
{
  "Migration": {
    "Enabled": true,
    "DryRun": false,
    "Version": "1",
    "UsersMode": "CreateOnly",
    "MigrateClients": true,
    "MigrateRefreshTokens": false,
    "LeaseWaitMinutes": 10,
    "StartupDelaySeconds": 30,
    "Source": { "ConnectionString": "Server=...;Database=Identity;..." }
  }
}
```

El ejecutor:

1. Espera `StartupDelaySeconds` (los servicios de carga desde la configuración terminan primero; el arranque nunca se bloquea).
2. Se omite si ya existe un marcador `Completed` que no sea `DryRun` para `Version`.
3. Espera hasta `LeaseWaitMinutes` a convertirse en líder del clúster (solo un pod ejecuta la migración).
4. Escribe un marcador `Started`, ejecuta el motor y después un marcador `Completed`/`Failed` con el informe.

Perder el liderazgo a mitad de la ejecución cancela el motor; el nuevo líder vuelve a ejecutarla, lo cual es seguro
porque cada pasada es idempotente. Consulte el progreso en `GET /admin/migration/status` (protegido por la política
`IdentityAdmin`).

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(Sin separador `--` después del nombre de la imagen). O desde el código fuente:

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

La línea de comandos se comprueba antes de conectarse a nada o de escribir nada. Un argumento que la herramienta no conoce, una opción sin su valor o un valor que no puede leer (un conmutador al que se le da algo distinto de `true` o `false`, un modo que no existe) se notifica y la herramienta sale con `1`. Un conmutador sin más significa `true`, `--dry-run` es lo mismo que `--DryRun`, y los nombres y valores no distinguen mayúsculas de minúsculas. `--help` enumera las opciones. Una ejecución de prueba no escribe nada en el destino ni crea tablas en él.

## Qué se migra {#what-gets-migrated}

| Origen (SQL Server) | Destino | Notas |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Usuarios + índices de correo y nombre | Los id se conservan literalmente. Incorporación de claims: `given_name`→FirstName, `family_name`→LastName, `company`→CompanyName, `org_id`→OrganizationId (también las variantes xmlsoap); los claims de correo se descartan; todo lo demás → atributos personalizados. Los tipos de claim se comparan sin distinguir mayúsculas y minúsculas, así que `Company`, `company` y `COMPANY` son un único claim y cualquier otro tipo de claim, `Industry` por ejemplo, llega como un único atributo personalizado en cualquier combinación de mayúsculas y minúsculas; los claims se leen en orden de `Id` del claim y gana la última fila de cada tipo. Los hashes de contraseña nulos (usuarios que solo usan SSO externo) no son un problema. Si el `AspNetUsers` de origen las tiene, también se trasladan las columnas `FirstName`, `LastName`, `DateCreated`, `IsBlocked`, `IsDeleted`, `ChangePassword` y `PhoneNumberConfirmed` (esquemas de estilo IdentityExpress; un esquema Duende simple sin ellas se migra como antes): una columna `FirstName`/`LastName` no vacía prevalece sobre los claims `given_name`/`family_name`, un usuario bloqueado o eliminado se migra inactivo (`IsActive = false`, de modo que no puede iniciar sesión), `DateCreated` pasa a ser la fecha de creación del usuario (si no, la hora de la migración), `ChangePassword` obliga al usuario a cambiar su contraseña en su primer inicio de sesión con contraseña, y `PhoneNumberConfirmed` se conserva junto al número de teléfono (véase más abajo). Los hashes BCrypt, ASP.NET Identity V2 y ASP.NET Identity V3 (todos los PRF de Microsoft: HMAC-SHA1, SHA256, SHA512) se verifican sin cambios y se actualizan a PBKDF2 nativo en el siguiente inicio de sesión. |
| `AspNetUserLogins` | UserLogins | Un inicio de sesión que el destino tiene en otro usuario permanece allí, con una advertencia; de varias filas de origen para un mismo proveedor y clave, gana la de un usuario no eliminado, después no bloqueado y por último el id de usuario más bajo |
| `AspNetRoles` + `AspNetUserRoles` | Roles + vínculos de rol de usuario | Un mapa de id de rol→nombre resuelve las asignaciones de los usuarios |
| `ApiScopes` + `IdentityResources` | Ámbitos | Los nombres existentes (cargados desde la configuración) se omiten; se copian los claims de los ámbitos |
| `Clients` de Duende + tablas hijas | Clientes | Secretos etiquetados como `SHA256$`/`SHA512$` según la longitud del resumen (los demás se descartan con una advertencia); los secretos caducados se omiten; los clientes cargados desde la configuración prevalecen (se omiten) |
| `ApiResources` de Duende | (aplanado) | Audiencias → clientes creados por la migración; claims de recursos → ámbitos creados por la migración |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | El CSV de `AllowedDomains` se divide en registros de dominio SSO |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | La misma división de dominios |
| `AspNetUserTokens` (`AuthenticatorKey`, `RecoveryCodes`) | MfaCredentials | Secreto TOTP base32→protegido (`duende-totp`); códigos de recuperación con hash (`duende-rc-{n}`); solo para un usuario con `TwoFactorEnabled`; se escribe antes que la fila de un usuario que la ejecución crea; se omite un usuario que ya está en el destino con alguna credencial confirmada |
| `PersistedGrants` de Duende (tokens de actualización) | Concesiones | **No es posible con Duende estándar**; consulte más abajo. Requiere `MigrateRefreshTokens` *y* `SourceGrantKeysAreUnhashed`; de lo contrario se omite con una advertencia y los usuarios vuelven a iniciar sesión. |

### Cambio de contraseña, confirmación del teléfono, claims y tipos de columna {#password-change-phone-confirmation-claims-and-column-types}

Estas columnas y claims opcionales de `AspNetUsers` se leen cuando el origen los tiene; un origen sin ellos se migra como antes.

- **`ChangePassword` se convierte en un cambio de contraseña obligatorio.** Un usuario cuya columna `ChangePassword` está activada (un `bit`, o un tipo entero donde cualquier valor distinto de cero cuenta como activado; una columna ausente o un NULL cuentan como desactivado) se migra marcado como `PasswordChangeRequired`. La marca no impide que la contraseña funcione, impide la sesión: en el primer inicio de sesión con contraseña del usuario, una vez superadas la contraseña y cualquier paso de MFA que el usuario tenga o deba registrar, no se emite ninguna sesión y el inicio de sesión responde `403` con `password_change_required` y un `resetToken` de un solo uso, el mismo tipo de token que lleva un correo de contraseña olvidada. La aplicación de inicio de sesión lleva esa respuesta a su página de restablecimiento (`/reset-password?p=<token>&reason=password_change_required`), que explica por qué está allí el usuario; al establecer allí la nueva contraseña se borra la marca, y el siguiente inicio de sesión es uno normal. Solo se controlan los inicios de sesión con contraseña: los de SAML, OIDC y passkey no. Consulte [API de autenticación](auth-api#login).
- **`PhoneNumberConfirmed` se traslada** (se lee igual que `ChangePassword`) y la API de administración lo devuelve junto a `phone`: `phoneNumberConfirmed` en las respuestas de obtener, listar, buscar, por correo y actualizar (consulte [API de administración](admin-api#users)). Los tokens y userinfo no cambian: `phone_number_verified` no se emite.
- **Todos los tipos de claim, sea cual sea su capitalización, `Company` e `Industry` entre ellos.** `Company`, `company` y `COMPANY` establecen todas el nombre de empresa del usuario, y cualquier otro tipo de claim es un único atributo personalizado sea cual sea su capitalización: `Industry`, `industry` e `INDUSTRY` llegan como uno solo (con la grafía de la fila de claim que se leyó en último lugar).
- **Las columnas de marca ilegibles hacen fallar la pasada de usuarios.** Una columna `ChangePassword`, `PhoneNumberConfirmed`, `IsBlocked` o `IsDeleted` que no sea ni `bit` ni un tipo entero hace fallar la pasada de usuarios y no escribe ningún usuario, en lugar de migrarlos como si la marca estuviera desactivada.
- **Tipos de columna del origen.** Se lee un `DateCreated` de tipo `datetimeoffset`, `datetime` o `datetime2` (`datetime` y `datetime2` no llevan desfase y se leen como UTC), y una base de datos de origen creada con una intercalación sensible a mayúsculas y minúsculas (por ejemplo `Latin1_General_100_CS_AS`) se migra sin perder nada. La suite de pruebas migra una de cada.

### Una dirección de correo, un usuario {#one-email-address-one-user}

Authagonal guarda un usuario por dirección de correo, comparada sin distinguir mayúsculas y minúsculas, y un origen Duende puede tener varios. La pasada de usuarios da la dirección a uno de ellos y omite el resto, con una advertencia que nombra ambos ids:

1. un usuario que ya está en el destino la conserva, salvo que un `Upsert` lo mueva a otra dirección;
2. en `CreateOnly` no se reescribe una fila que ya está en el destino, así que no puede ganar una dirección que allí no tiene;
3. en los demás casos, una fila del origen no eliminada gana a una eliminada, después una no bloqueada gana a una bloqueada y por último el id más bajo en orden ordinal.

Una fila que el destino rechaza se vuelve a intentar después de las demás, mientras con ello se escriba otra fila, de modo que en `Upsert` una dirección que un usuario ha dejado llega al usuario que la tiene ahora, se escriba quien se escriba primero. Dos usuarios que han intercambiado sus direcciones se bloquean mutuamente; ambos se notifican y quedan como estaban.

Para un usuario omitido sin fila en el destino no se escribe nada que dependa de su id (inicios de sesión externos, MFA, tokens de actualización), y cada pasada cuenta como omitido lo que ha dejado fuera. Un usuario omitido que ya tiene una fila la conserva tal cual: no se aplica nada más de lo que el origen dice sobre esa fila, incluida la desactivación, aunque sus inicios de sesión, factores y tokens de actualización se siguen copiando. La advertencia lo indica. Una fila omitida es una advertencia, no un error: la ejecución se completa y la CLI termina con `0`, así que lea las advertencias del informe. Para dar la dirección a otra fila, corrija los correos en el origen (y elimine del destino a quien la tiene, si ya está allí) y vuelva a ejecutar.

### Usuarios con doble factor {#two-factor-users}

`TwoFactorEnabled` se traslada como `MfaEnabled`, se pueda copiar un factor o no. Solo se migran una clave de autenticador y los códigos de recuperación, y solo para un usuario con el doble factor activado: ASP.NET Identity crea la clave en la primera visita a su página de configuración, así que con el doble factor desactivado puede que nunca se haya verificado, y no se copian ni ella ni los códigos de recuperación. En ASP.NET Identity, un doble factor sin clave de autenticador suele significar códigos por correo electrónico o SMS, que no tienen nada que copiar. Desactivar la MFA para esos usuarios eliminaría una protección que tenían, así que permanece activada: en su siguiente inicio de sesión (con contraseña, o a través de una conexión SAML u OIDC que desafíe con MFA) se les pide configurar un factor antes de obtener una sesión, sea cual sea el `MfaPolicy` del cliente. Hasta entonces, solo su primer factor decide quién se inscribe.

Un usuario que la ejecución crea recibe su clave de autenticador y sus códigos de recuperación antes que su fila, de modo que la ejecución puede escribir en un destino que ya está atendiendo inicios de sesión. El mismo orden se aplica cuando un `Upsert` activa la MFA de un usuario que ya está allí. Si un factor no se puede guardar, la fila no se escribe, la pasada de usuarios falla y volver a ejecutar la completa. Hasta que la pasada de MFA del final llegue a ellos, un usuario que activa el doble factor en el origen mientras la ejecución está leyendo usuarios aún puede tener la MFA activada y ningún factor, igual que uno que [una ejecución anterior dejó así](#before-you-upgrade-finish-an-unfinished-migration).

Una repetición con `Upsert` no desactiva la MFA de un usuario que la tiene activada y con un factor confirmado en el destino, diga lo que diga el origen. Por tanto, desactivar el doble factor en el origen después de migrar a ese usuario no le llega; restablézcalo en el destino si es lo que quiere.

**Limitación conocida: cuentas migradas por una versión o compilación anterior.** Su ejecución copiaba la clave y los códigos de recuperación de usuarios con el doble factor desactivado, y su repetición con `Upsert` podía desactivar la MFA por encima de un factor inscrito en el destino. Ejecutar esta versión no cambia ninguna de las dos cosas. Los candidatos son los usuarios del origen con `TwoFactorEnabled` en false; `GET /api/v1/profile/{userId}/mfa` muestra cuál necesita atención:

- `enabled` es `false` mientras `methods` lista un factor cuyo nombre no termina en `(pending)`: la MFA está desactivada con un factor registrado, y una contraseña sola puede añadir un método de inicio de sesión.
- `methods` lista el id `duende-totp` o `duende-rc-{n}`: la clave del origen o un código de recuperación está en la cuenta y se acepta como segundo factor en cuanto la MFA está activada.

`DELETE /api/v1/profile/{userId}/mfa` quita todos los factores, desactiva la MFA y cierra las sesiones del usuario; con una política `Required` vuelve a inscribirse en el siguiente inicio de sesión. `DELETE /api/v1/profile/{userId}/mfa/{credentialId}` quita uno.

La ejecución advierte con el número de usuarios que traslada con la MFA activada y ningún factor (una configuración de factor que nunca se completó no cuenta como tal) y los ids de los primeros 20 (por orden de id), para que pueda avisarles de antemano o restablecerlos.

## Opciones {#options}

| Opción | Valor por defecto | Descripción |
|---|---|---|
| `Enabled` | `false` | Interruptor general del ejecutor alojado |
| `DryRun` | `false` | Recorre el origen y genera el informe de validación completo (juego de caracteres y longitud de los id, correos duplicados, inventario de tablas y columnas, recuentos por pasada) sin escribir nada. Sus recuentos de usuarios e inicios de sesión y sus advertencias de colisión son los de una ejecución real contra el destino tal como está, con una excepción: una ejecución de prueba no repara ningún índice, así que, cuando un usuario del destino que no está indexado por correo comparte una dirección, puede nombrar al otro como ganador |
| `Version` | `"1"` | Marcador de ejecución. Increméntelo para volver a ejecutar un barrido de diferencias. Solo un marcador `Completed` que no sea `DryRun` impide volver a ejecutar |
| `UsersMode` | `CreateOnly` | `CreateOnly` omite los usuarios existentes; `Upsert` los sobrescribe. **Nunca use `Upsert` después de la transición**: escribe el origen encima de lo que ha cambiado aquí desde entonces (contraseñas, bloqueos, desactivaciones, el sello de seguridad, campos del perfil). La MFA sigue activada para un usuario con un factor confirmado aquí. [Qué se sobrescribe](#what-an-upsert-rerun-overwrites). |
| `MigrateClients` | `true` | Migra los clientes OAuth. Los clientes cargados desde la configuración siempre prevalecen y los clientes existentes se omiten |
| `MigrateRefreshTokens` | `false` | Incluye los tokens de actualización activos. Requiere `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | Afirma que `PersistedGrants.Key` del origen contiene los identificadores literalmente. Solo es cierto para un fork con un almacén de concesiones personalizado |
| `Source:ConnectionString` | *(ninguno)* | Conexión al SQL Server de Duende de origen |
| `MaxDegreeOfParallelism` | `32` | Concurrencia de escritura acotada para las pasadas de gran volumen (usuarios, inicios de sesión externos, MFA, tokens de actualización). Redúzcala para cuentas pequeñas o propensas a la limitación; `1` es totalmente secuencial |
| `LeaseWaitMinutes` | `10` | Ejecutor alojado: deja de esperar el liderazgo del clúster pasado este tiempo; un reinicio posterior lo vuelve a intentar |
| `StartupDelaySeconds` | `30` | Ejecutor alojado: retardo antes de empezar, para que los servicios de carga desde la configuración terminen y el arranque no se bloquee |

## Idempotencia y barridos de diferencias {#idempotency--delta-sweeps}

Cada pasada es idempotente (se omite si ya existe, id de MFA deterministas), así que es seguro volver a ejecutar la
migración. Una ejecución detenida entre la escritura de la fila de un usuario y la de su índice de correo deja a ese usuario sin posibilidad de ser encontrado por correo hasta la siguiente ejecución, que lo indexa.
Ejecútela días antes de la transición y después incremente `Version` para un barrido final de diferencias
cerca de la transición, que recoja los usuarios registrados desde entonces. Los registros existentes se omiten (o se
actualizan con `Upsert`), nunca se duplican.

Ejecute una sola migración a la vez: ni la CLI junto al ejecutor alojado, ni dos ejecuciones de la CLI. Una ejecución que descubre que otra acaba de escribir la fila de un usuario retira los factores que había escrito para ese usuario, que son también los de la otra ejecución. Su pasada de MFA los copia de nuevo, pero si su pasada de usuarios falla, el usuario se queda con la MFA activada y ningún factor.

### Qué sobrescribe una nueva ejecución con `Upsert` {#what-an-upsert-rerun-overwrites}

Para un usuario que ya está en el destino, una nueva ejecución con `Upsert` sustituye el registro del usuario por uno construido a partir del origen. No se combina nada, así que se pierde todo lo que se haya cambiado aquí desde entonces:

- **Contraseña**: el hash del origen. Una contraseña establecida o restablecida aquí desaparece, y un usuario sin contraseña en el origen no tiene ninguna después. Se descarta un cambio de contraseña o de claims que aún esperaba la confirmación de la dirección.
- **Sello de seguridad**: el del origen, o uno nuevo donde el origen no tiene.
- **Bloqueo e intentos fallidos**: el fin del bloqueo, si el bloqueo se aplica y el número de inicios de sesión fallidos son los del origen, así que se levanta un bloqueo puesto aquí.
- **La desactivación se deshace**: el usuario queda activo salvo que el origen tenga `IsBlocked` o `IsDeleted` marcado para él.
- **La eliminación por SCIM se deshace**: se quita la marca de eliminación, y también el id externo y la constancia de qué cliente SCIM creó al usuario, de modo que ese cliente deja de verlo en los puntos de conexión SCIM de todo el inquilino.
- **Correo y su confirmación**: la dirección y `EmailConfirmed` del origen. Una cuenta que espera a que se demuestre una [dirección cambiada](scim#a-change-of-address) por un directorio sigue esperando, salvo que el origen tenga la dirección para la que se demostró por última vez.
- **Campos de perfil**: nombre, apellidos, empresa, id de organización y atributos personalizados son los de las columnas y claims del origen, así que se elimina un atributo añadido aquí. El teléfono, su confirmación y el cambio de contraseña obligatorio son también los del origen. Se borran la configuración regional y la hora del último inicio de sesión, y la fecha de creación es el `DateCreated` del origen o la hora de la ejecución.
- **Roles**: los de `AspNetUserRoles` del origen. Un rol concedido aquí se quita, y uno retirado aquí vuelve.
- **El restablecimiento de MFA se deshace**: para un usuario con la autenticación de dos factores activada en el origen que no ha registrado aquí ningún factor desde el restablecimiento, se vuelven a escribir la clave de autenticador y los códigos de recuperación del origen y se activa MFA. Un código de recuperación ya usado aquí vuelve a servir.

MFA sigue activado para un usuario con un factor confirmado aquí, los inicios de sesión externos añadidos aquí se mantienen y la ejecución no escribe pertenencias a organizaciones.

Una nueva ejecución con `CreateOnly` después de ese restablecimiento también vuelve a escribir esos factores, pero deja MFA desactivado, y configurar una aplicación de autenticación responde entonces `409`. Restablezca de nuevo al usuario para quitarlos.

Un usuario eliminado aquí ya no está en el destino, así que una nueva ejecución, en cualquiera de los dos modos, lo vuelve a crear.

**No vuelva a ejecutar la migración después de la puesta en producción.** Si tiene que hacerlo, desactive antes en el origen a los usuarios que aquí están desactivados o eliminados: marque `IsBlocked` o `IsDeleted` donde el origen tenga esas columnas, o sáquelos del origen, lo que deja su registro aquí tal como está.

## Qué NO se migra {#what-is-not-migrated}

- **Los tokens de actualización en vigor, con Duende estándar.** El `DefaultGrantStore` de Duende nunca persiste el
  identificador de un token de actualización: `PersistedGrants.Key` contiene `base64(SHA-256(handle + ":" + grantType))`,
  y el identificador presentado se vuelve a someter a hash en la búsqueda. Por tanto, el identificador no se puede
  recuperar de la base de datos de origen, y las filas migradas serían imposibles de canjear para siempre, lo que es
  peor que no migrarlas, porque el informe las cuenta como creadas y el fallo solo aflora en la primera renovación de
  token después de la transición. Planifique la transición asumiendo un nuevo inicio de sesión, o ejecute una capa de
  lectura dual durante la ventana de transición. `SourceGrantKeysAreUnhashed` solo existe para un fork cuyo almacén de
  concesiones persista los identificadores literalmente, y ese fork también se encarga de traducir
  `PersistedGrants.Data` de la forma `RefreshToken` de Duende a `RefreshTokenData`.
- **Tokens y grupos SCIM**, **aprovisionamientos de usuarios**: no tienen equivalente en Duende; empiezan vacíos. Si su aplicación ya tiene a las personas migradas, debe responder a `/try` para ellas con `alreadyExists: true`, o un primer aprovisionamiento fallido eliminará su cuenta en la aplicación (consulte [Aplicaciones que el usuario ya tenía](provisioning#apps-the-user-already-had)).
- **Claves de firma**: no está automatizado. Para mantener válidos los tokens existentes tras la transición, exporte la
  clave de firma RSA de Duende e impórtela en la tabla `SigningKeys` cerca de la transición.

## Estrategia de transición {#cutover-strategy}

¿Está actualizando un despliegue en el que una ejecución de migración anterior no terminó? Lea primero [Antes de actualizar](#before-you-upgrade-finish-an-unfinished-migration).

1. Despliegue en modo inactivo (`Enabled=false`).
2. `Enabled=true, DryRun=true` → reinicie → revise el informe en `/admin/migration/status`.
3. `DryRun=false` → reinicie → verifique que el marcador sea `Completed` y compruebe algunos inicios de sesión.
4. Incremente `Version` para el barrido final de diferencias y después apunte los clientes y BFF a Authagonal.
   **Cuente con un nuevo inicio de sesión forzado**; consulte más arriba.
5. Supervise; la reversión consiste en volver a apuntar al despliegue de Duende, que queda intacto.

## Importación de usuarios desde NDJSON {#ndjson-user-import}

Una segunda fuente de importación independiente en el mismo paquete `Authagonal.Migration`: un archivo NDJSON plano
(un objeto JSON por línea) en lugar de una conexión a una base de datos en vivo, y solo usuarios, sin clientes, roles,
ámbitos ni configuración de federación. Está pensada para migrar la tabla de usuarios propia de una aplicación heredada
(un almacén de ASP.NET Identity hecho a mano, una tabla de Rails/Devise exportada a bcrypt, una aplicación Node con
scrypt, ...) de modo que las personas sigan iniciando sesión con su contraseña antigua mientras esta se rehashea de
forma transparente a PBKDF2 nativo en su siguiente inicio de sesión correcto, la misma vía de rehash diferido en la
que se apoya el importador de Duende descrito arriba.

### Esquema del registro {#record-schema}

Un objeto JSON por línea. `email` es el único campo obligatorio; todos los demás son opcionales. **Los campos de nivel
superior desconocidos hacen fallar esa línea** (estricto por defecto) salvo que se pase `--AllowUnknownFields true`.

| Campo | Tipo | Notas |
|---|---|---|
| `email` | string | Obligatorio. Debe ser una dirección de correo plausible. Clave de duplicados sin distinguir mayúsculas y minúsculas. |
| `username` | string | Sin columna propia en `AuthUser`; se guarda en `CustomAttributes["username"]`. |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | Sin columna propia; se guarda en `CustomAttributes["displayName"]`. |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`. Si falta, toma `false`. |
| `passwordHash` | string | → `AuthUser.PasswordHash`, almacenado **literalmente**. Cualquier formato que `PasswordHasher` reconozca al iniciar sesión (bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`, ASP.NET Identity V3, scrypt `$s2$`) se verifica sin cambios y a partir de ahí se actualiza a PBKDF2 nativo. No se inspecciona más allá de comprobar que no esté vacío; un hash mal formado simplemente no se verifica al iniciar sesión, igual que ocurriría fuera de la migración. Omítalo para usuarios que solo usan SSO o que no usan contraseña. |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | Se combina en `AuthUser.CustomAttributes` |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`. Si falta, el usuario queda activo. Desactivar una cuenta existente también anula los enlaces que se le enviaron, véase más abajo. |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`. Si falta, toma la hora de la importación. |
| `externalId` | string | → `AuthUser.ExternalId`, el mismo campo que el importador de Duende ocupa con el id de usuario de la base de datos de origen. |

Cuando `--OnDuplicate update` desactiva una cuenta activa (`"disabled": true`), los enlaces de restablecimiento de contraseña,
de invitación y de verificación de correo que se le enviaron dejan de funcionar, y siguen muertos si la cuenta se
vuelve a activar: la importación da a la cuenta un nuevo sello de seguridad y elimina sus grants de restablecimiento y de
invitación. Volver a importar el mismo registro no cambia ninguna de las dos cosas. Solo se anulan los enlaces; a diferencia de
la desactivación por un administrador, la importación no revoca los demás grants de la cuenta, como los tokens de
actualización.

Archivo de ejemplo (5 líneas):

```ndjson
{"email":"ada.lovelace@legacy.example.com","givenName":"Ada","familyName":"Lovelace","passwordHash":"$2b$12$KIXQ8N6Qe0m6b6b6b6b6bOQe0m6b6b6b6b6b6b6b6b6b6b6b6b6b6","roles":["admin"],"organizationId":"org-legacy-1","externalId":"42"}
{"email":"bob@legacy.example.com","emailVerified":true,"attributes":{"dept":"eng"},"createdAt":"2019-03-04T00:00:00Z"}
{"email":"carol@legacy.example.com","disabled":true,"phoneNumber":"+61400000000"}
{"email":"dave@legacy.example.com","username":"dave1998","displayName":"Dave K."}
{"email":"erin@legacy.example.com"}
```

### CLI {#cli-1}

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- import-ndjson-users \
    --Input ./users.ndjson \
    --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
    --DryRun true \
    --OnDuplicate skip \
    --BatchSize 500 \
    --AllowUnknownFields false \
    --ContinueOnError false \
    --AllowPlaintextPii true
```

El mismo destino (Azure Table Storage) y la misma salvaguarda de PII en texto plano que la CLI de Duende anterior:
esta fuente escribe filas `AuthUser` directamente en Table Storage sin ningún `IFieldCipher`/`IIndexTokenizer`
registrado por el host, así que se niega a ejecutarse salvo que `--AllowPlaintextPii true` confirme que el destino no
tiene ninguno de los dos configurado (o que, en su lugar, conecte `NdjsonUserImportEngine` al contenedor de DI del
propio host, donde esos puntos de extensión sí se resuelven). A diferencia de la CLI de Duende, no hay salvaguarda
`--AllowPlaintextSecrets`: esta fuente nunca escribe semillas TOTP de MFA ni secretos de clientes OAuth, solo campos
del perfil del usuario y un hash de contraseña almacenado literalmente.

### Opciones {#options-1}

| Opción | Valor por defecto | Descripción |
|---|---|---|
| `--Input` | *(obligatorio)* | Ruta al archivo NDJSON |
| `--Target:ConnectionString` | *(obligatorio)* | Cadena de conexión de Azure Table Storage |
| `--DryRun` | `false` | Analiza y valida cada línea, resuelve los duplicados frente al destino y genera el informe completo, sin escribir nada |
| `--OnDuplicate` | `skip` | Cómo tratar una línea cuyo correo (sin distinguir mayúsculas y minúsculas) ya coincide con un usuario existente: `skip` (lo deja intacto, idempotente), `update` (combina los campos presentes en la línea sobre el usuario existente) o `fail` (aborta la ejecución sin más) |
| `--BatchSize` | `500` | Cada cuántas líneas se escribe una línea de registro de progreso. No es un mecanismo de escritura por lotes: `IUserStore` no tiene API masiva, así que cada importación o actualización sigue siendo una llamada al almacén |
| `--AllowUnknownFields` | `false` | Acepta e ignora las propiedades JSON de nivel superior ajenas al esquema anterior, en lugar de hacer fallar la línea |
| `--ContinueOnError` | `false` | Sale con 0 aunque una o más líneas no hayan podido analizarse o validarse. No se aplica a `--OnDuplicate fail`, que siempre aborta la ejecución sea cual sea esta opción |

### Salida del resumen y códigos de salida {#summary-output--exit-codes}

El informe se imprime como JSON: `TotalLines`, `Imported`, `Updated`, `Skipped`, `Failed` y los primeros
20 `Failures` (`LineNumber` + `Reason`). Las líneas en blanco no se cuentan en ninguna parte. Códigos de salida:

- `0`: éxito (o `--ContinueOnError true` con una o más líneas fallidas)
- `1`: una o más líneas no pudieron analizarse o validarse, y no se estableció `--ContinueOnError`
- `2`: la ejecución se abortó: `--OnDuplicate fail` encontró un correo existente

Si falta una opción obligatoria o hay un argumento que la herramienta no entiende, también sale con `1`, antes de conectarse a nada.

### Idempotencia {#idempotency}

El valor por defecto `--OnDuplicate skip` hace que volver a ejecutar con un archivo sin cambios no haga nada la
segunda vez: toda línea cuyo correo ya existe se cuenta como omitida y no se escribe nada. `update` también se puede
volver a ejecutar con seguridad (siempre vuelve a aplicar los mismos campos); `fail` es para una importación única
que nunca debe colisionar en silencio con cuentas existentes.

### Qué NO se importa {#what-is-not-imported}

- **Roles, ámbitos, clientes OAuth, configuración de federación.** Esta fuente es solo de usuarios: consulte el
  importador de Duende descrito arriba si también los necesita.
- **Credenciales de MFA, inicios de sesión externos.** No forman parte del esquema; añádalos mediante los flujos
  estándar de configuración inicial de MFA y de SSO después de la importación.

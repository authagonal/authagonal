---
layout: default
title: Copia de seguridad y restauración
locale: es
---

# Copia de seguridad y restauración

Authagonal ofrece dos herramientas CLI para hacer copias de seguridad de los datos de Azure Table Storage y restaurarlos. Ambas son aplicaciones de consola .NET del directorio `tools/`, y ambas son envoltorios ligeros sobre el paquete NuGet `Authagonal.Backup`. Los hosts que necesiten copias de seguridad programadas, multiinquilino o fuera del sistema de archivos pueden usar la biblioteca directamente (consulte [Uso de la biblioteca](#using-the-library)).

## Copia de seguridad {#backup}

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### Opciones {#options}

| Opción | Descripción |
|---|---|
| `--connection-string <conn>` | Cadena de conexión de Azure Table Storage (o establezca la variable de entorno `STORAGE_CONNECTION_STRING`) |
| `--output <dir>` | Directorio de salida (predeterminado: `./backups`) |
| `--incremental` | Solo copia las entidades modificadas desde la última copia de seguridad |
| `--tables <t1,t2,...>` | Lista de tablas separadas por comas (predeterminado: todas las tablas de Authagonal) |
| `--prefix <prefix>` | Prefijo de los nombres de tabla (para almacenamiento multiinquilino) |
| `--gzip` | Comprime los archivos de copia de seguridad con gzip (`.jsonl.gz`) |
| `--encryption-key <base64>` | Clave de cifrado de claves AES-256 de 32 bytes. Cifra todos los archivos de datos y el archivo `_tombstones`. Guárdela **fuera** del destino de la copia de seguridad. También lee `BACKUP_ENCRYPTION_KEY` (preferible; consulte más abajo). |
| `--manifest-key <base64>` | Clave HMAC de ≥32 bytes. Firma el manifiesto para que la restauración pueda demostrar que los hashes registrados no se reescribieron junto con los archivos. Guárdela **fuera** del destino de la copia de seguridad. También lee `BACKUP_MANIFEST_KEY` (preferible; consulte más abajo). |
| `--dry-run` | Muestra qué se copiaría sin escribir nada |

Ambas herramientas comprueban toda la línea de comandos antes de conectarse a nada. Un argumento que no conocen, una opción sin su valor o un valor que no pueden leer (un conmutador al que se le da algo distinto de `true` o `false`, un `--mode` desconocido) se notifica y la herramienta sale con `1`. Un conmutador sin más significa `true`, `--DryRun` es lo mismo que `--dry-run`, los nombres y valores de los conmutadores y modos no distinguen mayúsculas de minúsculas, `--name=value` funciona igual que `--name value` y `--help` enumera las opciones.

### Formato de salida {#output-format}

Cada copia de seguridad crea un directorio con marca de tiempo:

```
backups/
  20260329-120000/          (full backup)
    Users.jsonl
    Clients.jsonl
    Grants.jsonl
    ...
    _manifest.json
  20260329-180000-incr/     (incremental, compressed)
    Users.jsonl.gz
    _tombstones.jsonl.gz
    _manifest.json
```

Con `--prefix`, las copias de seguridad se anidan un nivel más abajo, bajo el prefijo: `backups/acmecorp/20260329-120000/`.
Esto es lo que impide que colisionen las copias completas de dos inquilinos que van a parar al mismo directorio `--output` en el mismo
segundo. El id de la copia de seguridad sigue siendo una simple marca de tiempo `yyyyMMdd-HHmmss[-incr]` con
resolución de un segundo y sin prefijo, por lo que, sin el anidamiento, dos prefijos copiados en el
mismo segundo obtendrían el mismo id y, por tanto, el mismo directorio. Apunte `--input` al
directorio anidado para restaurar desde él (`--input backups/acmecorp/20260329-120000`); las ejecuciones sin prefijo
no se ven afectadas y mantienen la estructura plana mostrada arriba.

Cada archivo `.jsonl` contiene un objeto JSON por línea (uno por entidad de la tabla). Con `--gzip`, los archivos se comprimen como `.jsonl.gz`. El `_manifest.json` registra el id de la copia de seguridad, la marca de tiempo, el modo (`full` o `incremental`), la compresión, la marca de agua incremental, el número de entidades por tabla, el número de tombstones, qué tablas (si las hay) se leyeron mediante el registro de cambios (`ChangeLogTables`; null significa cobertura de escaneo completo) y los hashes SHA-256 de los archivos para la verificación de integridad.

Las copias de seguridad incrementales también escriben un archivo `_tombstones.jsonl(.gz)` que registra las eliminaciones desde la marca de agua: una línea por fila eliminada con `Table`, `PartitionKey`, `RowKey` y `DeletedAt`. La restauración los reproduce para que las filas eliminadas no reaparezcan (consulte [Reproducción de tombstones](#tombstone-replay)).

Los valores de las entidades se conservan exactamente en el viaje de ida y vuelta: cada fila copiada lleva un marcador de formato `"@v"` y una anotación explícita `"{column}@odata.type"` (`Edm.Guid`, `Edm.DateTime`, `Edm.Binary`, `Edm.Int64`, `Edm.Double`) para cada columna que JSON no puede representar sin ambigüedad, de modo que la restauración vuelve a escribir los tipos originales en lugar de valores convertidos a cadena o deducidos de nuevo.

### Verificación de integridad {#integrity-verification}

Cada manifiesto de copia de seguridad incluye un diccionario `FileHashes` que asigna a cada nombre de archivo su hash SHA-256. La restauración verifica toda la copia de seguridad antes de cambiar nada: cada archivo dentro del alcance, incluido el archivo de tombstones, se copia en un archivo temporal, se comprueba con su hash registrado, se descifra, se descomprime y se analiza línea por línea, y las filas se escriben después a partir de esas mismas copias, de modo que los bytes comprobados son los bytes que se escriben. Un archivo que no supera alguno de estos pasos, un archivo de datos ausente del manifiesto o un archivo listado en el manifiesto que falta en el almacén hacen que se rechace la restauración sin tocar el destino, y el mensaje nombra el archivo. `--dry-run` ejecuta las mismas comprobaciones. Las copias de seguridad escritas antes de que existieran los hashes de integridad (sin `FileHashes`) no se pueden verificar y se rechazan salvo con `--allow-unverified`. Una copia de seguridad que no capturó nada (todas las tablas y el número de tombstones a cero) no escribe ningún archivo y por tanto no tiene hash; se restaura sin esa opción, y un archivo que se encuentre en ella se rechaza por no estar listado. Un id de copia de seguridad sin manifiesto y sin archivos se rechaza como no encontrado, se establezcan las opciones que se establezcan. Una copia cuyo manifiesto registra filas para una tabla dentro del alcance que no tiene archivo de datos se rechaza en todos los modos de restauración, con la verificación activada o desactivada; `--tables` puede restaurar las demás tablas, salvo que el manifiesto registre además un hash del archivo que falta, lo que rechaza la restauración completa mientras la verificación está activada. La combinación y la consolidación también rechazan una entrada así, y además una cuyo archivo de datos de una tabla registrada con filas no contenga ninguna. Una copia cuyo manifiesto registra eliminaciones y que no contiene ningún archivo de tombstones se rechaza en los mismos casos, ya que de lo contrario las filas eliminadas permanecerían; `--tables` no levanta este rechazo. `RestoreOptions.ApplyTombstones = false` restaura sus filas sin las eliminaciones (`Authagonal.Restore` no tiene una opción para ello), salvo que el manifiesto registre un hash del archivo que falta y la verificación esté activada. La verificación se puede desactivar mediante código con `RestoreOptions.VerifyIntegrity` (predeterminado: `true`); aun así, todos los archivos se leen y analizan antes de que nada cambie.

Antes de tocar la primera tabla, cada nombre de tabla que la restauración escribiría, incluido `--prefix`, se comprueba con las reglas de Azure (de 3 a 63 letras y dígitos, sin empezar por un dígito, y distinto de `tables`), también en una ejecución de prueba.

Las tablas se aplican después una a una en el orden del conjunto de tablas (`Users` primero), las eliminaciones de cada tabla después de sus filas. Si el servicio de almacenamiento falla a medias, el error nombra las tablas completadas, la que está en curso y las que no se han empezado; vuelva a ejecutar la restauración una vez corregida la causa. Una fila individual que el servicio rechaza (una respuesta 4xx) se cuenta como error y la restauración continúa. Una ejecución de prueba no puede predecir un rechazo, así que sus recuentos pueden diferir de los de la ejecución real: cuenta la fila como restaurada y, si la fila se eliminó y luego se volvió a crear, omite la eliminación, que la ejecución real aplica cuando la fila nueva se rechaza. El directorio temporal (`TMPDIR`) necesita espacio para todos los archivos dentro del alcance a la vez, con su tamaño almacenado. Las copias contienen lo que contiene el archivo de copia de seguridad (texto cifrado en una copia cifrada), se eliminan cuando termina la restauración y, en Linux y macOS pero no en Windows, se crean legibles solo por su propietario; en Linux y macOS no tienen nombre en disco mientras están abiertas, así que un proceso terminado a la fuerza no deja ninguna.

### Pase las claves por variable de entorno, no en la línea de comandos {#pass-the-keys-by-environment-variable-not-on-the-command-line}

Ambas herramientas leen `BACKUP_ENCRYPTION_KEY` y `BACKUP_MANIFEST_KEY`, y una copia de seguridad programada debe usarlas.

Una opción pasa a formar parte de la línea de comandos del proceso. En Kubernetes eso significa que la especificación del CronJob contiene literalmente la
KEK en base64 y la clave HMAC, de modo que cualquiera con `get`/`list` sobre los cronjobs o pods de ese espacio de nombres puede leer ambas
con `kubectl get cronjob -o yaml`, un conjunto de entidades de seguridad mucho más amplio que quienes tienen acceso al Secret, y uno que
se concede habitualmente a paneles de solo lectura y a cuentas de servicio de CI. Los mismos valores son visibles en
`/proc/<pid>/cmdline` para cualquier proceso del nodo, y en el historial de shell o el registro de CI que haya compuesto el
comando. `--connection-string` tiene una vía por variable de entorno precisamente por este motivo; las dos claves que protegen
la copia de seguridad no la tenían.

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

Si se establecen ambas, la opción sigue prevaleciendo, por lo que una restauración interactiva puntual no necesita ningún cambio.

Los hashes establecen que la copia de seguridad coincide con el manifiesto, no que ninguno de los dos sea auténtico: el manifiesto está en el mismo destino que los datos, así que quien pueda reescribir `Clients.jsonl.gz` puede reescribir la línea que registra su hash. `--manifest-key` cierra esa vía: la copia de seguridad calcula el HMAC del manifiesto, la restauración lo verifica y la clave está en un lugar al que no puede llegar quien escribe la copia de seguridad. **La restauración falla en modo cerrado**: sin `--manifest-key` la rechaza en lugar de advertir, y `--allow-unauthenticated-manifest` es la exclusión explícita para las copias de seguridad escritas antes de que existiera la firma del manifiesto.

Un manifiesto registra `TablePrefix`, `Source` y `RequestedTables`, y su firma los cubre. Una versión que no conoce estas propiedades no puede autenticar un manifiesto firmado que contenga cualquiera de ellas: actualice lo que restaura o combina con una clave de manifiesto antes que lo que hace las copias, o a la vez. Los manifiestos firmados por versiones anteriores siguen verificándose.

### Copias de seguridad incrementales {#incremental-backups}

Pase `--incremental` para copiar solo las entidades modificadas desde la última copia de seguridad correcta. La herramienta usa la propiedad integrada `Timestamp` de Azure Table Storage para filtrar y registra la marca de agua máxima en un archivo `.lastbackup` del directorio de salida.

Si no existe ningún archivo `.lastbackup`, la primera ejecución incremental realiza una copia completa.

Cada filtro incremental por `Timestamp` resta un pequeño margen de seguridad (`BackupDefaults.WatermarkSkewMargin`, 5 minutos) antes de filtrar. La marca de agua procede del reloj de quien llama, mientras que las marcas de tiempo de las filas las pone el servicio de almacenamiento, por lo que, de lo contrario, una mutación confirmada dentro del desfase de relojes se perdería en esta ejecución y en todas las posteriores. Volver a leer el margen cuesta unas pocas filas duplicadas por ejecución, que la semántica de inserción o actualización de la restauración deduplica.

### Tablas predeterminadas {#default-tables}

La herramienta de copia de seguridad incluye por defecto todas las tablas de Authagonal (`BackupDefaults.Tables`):

`Users`, `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `Clients`, `Grants`, `GrantsBySubject`, `GrantsByExpiry`, `SigningKeys`, `SsoDomains`, `SamlProviders`, `OidcProviders`, `UpstreamRefreshTokens`, `UserProvisions`, `OwedCompensations`, `MfaCredentials`, `MfaChallenges`, `MfaWebAuthnIndex`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`, `ScimGroupRoleMappings`, `Roles`, `UserRoles`, `Scopes`, `BrandingSets`, `AgentProfiles`, `ProvisioningApps`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships`, `OrganizationEvents`

`OwedCompensations` contiene las eliminaciones de compensación que una transacción de [aprovisionamiento](provisioning#compensating-deletes-and-owed-deletes) fallida aún debe a una aplicación descendente.

`AgentProfiles`, `UserRoles` y `UpstreamRefreshTokens` están en el conjunto deliberadamente: sin ellas, un despliegue restaurado es, sin que se note, más débil que el copiado (los clientes agente pierden su techo y sus barreras de consentimiento, los roles están definidos pero nadie los tiene, y los tokens de actualización de origen desaparecen).

Las tablas transitorias (`SamlReplayCache`, `OidcStateStore`, `RevokedTokens`) se excluyen por defecto, ya que sus entradas están acotadas por la duración de los tokens; inclúyalas explícitamente con `--tables` si es necesario. El motor de copia de seguridad trata por separado la tabla de registro de cambios `Tombstones`, que no debe incluirse en la lista.

### Las claves de firma se excluyen por defecto {#signing-keys-are-excluded-by-default}

La tabla `SigningKeys` está en la lista de tablas predeterminada, pero **se filtra de las copias de seguridad por defecto** (`BackupOptions.IncludeSigningKeys`, predeterminado `false`; la CLI nunca lo activa). En los hosts que usan el origen de claves local (almacenado en tabla), esta tabla contiene la **clave privada** de firma de JWT, y escribirla en un archivo de copia de seguridad en texto plano permitiría falsificar tokens a cualquiera que lea la copia. Esto se aplica a **todos** los hosts: la firma de JWT no se delega en Vault Transit, por lo que no existe ninguna configuración en la que la tabla `SigningKeys` no contenga una clave privada.

> ⚠️ Inclúyala mediante `BackupOptions.IncludeSigningKeys` solo cuando el propio destino de la copia de seguridad esté cifrado en reposo y tenga control de acceso. Lo mismo se aplica al resto de la copia de seguridad: con el proveedor de secretos **de texto plano** predeterminado, las copias de seguridad también contienen sin cifrar los secretos de cliente de OIDC de origen y las semillas de TOTP / MFA. Consulte [Configuración → Proveedor de secretos](configuration#secret-provider).

### `--tables` nombra tablas del conjunto de copia de seguridad
{: id="--tables-names-tables-from-the-backup-set"}

Solo se pueden nombrar tablas del conjunto de tablas declarado (`BackupDefaults.Tables`, o `KnownTables` más abajo). Una tabla fuera de él se rechaza de entrada en lugar de
producir una copia de seguridad que la restauración rechazaría. La lista de permitidos de la restauración es ese mismo conjunto, por lo que una copia de seguridad que nombrara
cualquier otra tabla podría escribirse, convertirse en hash y firmarse, y después no restaurarse nunca. Las tablas transitorias (entradas de tokens
revocados, contadores de limitación de velocidad) se excluyen deliberadamente: caducan por sí solas, y restaurar filas obsoletas
no aporta nada.

## Restauración {#restore}

**Desactive los registros mientras restaura sobre un despliegue en funcionamiento.** El índice de correos y los perfiles de usuario se restauran desde tablas separadas. Un usuario nuevo cuya dirección está indexada a un usuario sin perfil se queda con la dirección, así que se puede registrar una dirección cuyo usuario aún no se ha restaurado. Bloquee `POST /api/auth/register` delante del servidor hasta que termine la restauración, y pause las demás vías que crean usuarios (aprovisionamiento SCIM, primer inicio de sesión a través de un proveedor de identidad, la API de administración).

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### Opciones {#options-1}

| Opción | Descripción |
|---|---|
| `--connection-string <conn>` | Cadena de conexión de Azure Table Storage (o establezca la variable de entorno `STORAGE_CONNECTION_STRING`) |
| `--input <dir>` | Directorio de la copia de seguridad desde el que restaurar |
| `--mode <mode>` | Modo de restauración: `upsert` (predeterminado), `merge` o `clean` |
| `--tables <t1,t2,...>` | Lista de tablas separadas por comas que se restauran (predeterminado: todos los archivos `.jsonl`/`.jsonl.gz` de la copia de seguridad) |
| `--prefix <prefix>` | Prefijo de los nombres de tabla (para almacenamiento multiinquilino) |
| `--clean-env <env>` | Con `--mode clean`, borra solo las filas de este entorno (prefijo de PartitionKey `<env>|`) |
| `--allow-clean-from-incremental` | Permite `--mode clean` contra una copia de seguridad incremental |
| `--allow-clean-all-envs` | Permite `--mode clean` sin `--clean-env`, vaciando la tabla entera |
| `--encryption-key <base64>` | La clave de cifrado de claves de 32 bytes con la que se escribió la copia de seguridad. Obligatoria para una copia de seguridad cifrada. También lee `BACKUP_ENCRYPTION_KEY`. |
| `--manifest-key <base64>` | La clave HMAC con la que se firmó la copia de seguridad. **Obligatoria** salvo con `--allow-unauthenticated-manifest`. También lee `BACKUP_MANIFEST_KEY`. |
| `--allow-unauthenticated-manifest` | Restaura sin `--manifest-key`, aceptando hashes que detectan la corrupción pero no la manipulación |
| `--allow-unencrypted` | Con `--encryption-key`, acepta una copia de seguridad que no está cifrada, o el archivo `_tombstones` en texto plano de una copia cifrada antigua restaurada sin `--manifest-key` (consulte [Reproducción de tombstones](#tombstone-replay)). Nunca acepta un archivo de datos en texto plano en una copia cifrada |
| `--allow-unverified` | Restaura una copia de seguridad cuyo manifiesto no lleva ningún hash de archivo |
| `--dry-run` | Muestra qué se restauraría y se limpiaría sin escribir ni eliminar |

### Modos de restauración {#restore-modes}

| Modo | Comportamiento |
|---|---|
| `upsert` | Inserta o reemplaza cada entidad. Los datos existentes se sobrescriben. |
| `merge` | Inserta o combina. Se conservan las propiedades existentes que no están en la copia de seguridad, salvo en una fila que la copia registra como eliminada y luego recreada, que se reemplaza por completo: una columna que solo existe en el destino se pierde. |
| `clean` | Elimina todos los datos existentes de cada tabla que la copia de seguridad capturó y después restaura. |

Los archivos de copia de seguridad comprimidos con gzip (`.jsonl.gz`) se detectan y descomprimen automáticamente; no se necesitan opciones adicionales.

Una restauración también hace retroceder las versiones de los [eventos de organización](organizations#organization-events) junto con el resto de los datos, así que todo consumidor de esos eventos debe descartar sus marcas de versión aplicada y [volver a leer el estado actual](organizations#applying-events-in-a-consumer) antes de aplicar más.

Una restauración limpia vacía cada tabla que enumera el manifiesto, incluida una que estaba vacía en el momento de la copia y por tanto no tiene archivo de datos, y cada tabla para la que la copia contiene un archivo de datos; `--tables` limita cuáles. `SigningKeys` no se toca salvo que se defina `RestoreOptions.IncludeSigningKeys`. Una tabla que el manifiesto no enumera y para la que la copia no contiene ningún archivo de datos no se toca: una añadida por una versión más reciente, una excluida de la copia con `--tables`, o una que no existía cuando se hizo la copia. Tampoco se toca una tabla enumerada que esté fuera del conjunto de tablas de esta restauración (`KnownTables`) y no tenga archivo de datos, y se emite un aviso; una que sí tenga archivo de datos hace que se rechace la restauración completa, y `--tables` no levanta ese rechazo. Restaurar una incremental con `--allow-clean-from-incremental` limpia solo las tablas para las que tiene datos. Las tablas limpiadas se imprimen (`RestoreResult.CleanedTables`), y con `--dry-run` se imprimen como `Would clean` y no se toca nada.

### Reproducción de tombstones {#tombstone-replay}

La restauración aplica el archivo `_tombstones` de la copia de seguridad, las eliminaciones de cada tabla después de sus filas: cada clave registrada se elimina de las tablas restauradas (`RestoreOptions.ApplyTombstones`, predeterminado `true`). Las eliminaciones de una copia incremental forman parte de su estado tanto como sus inserciones o actualizaciones; omitirlas haría reaparecer filas eliminadas, incluidas las borradas en virtud del RGPD, al restaurar una secuencia de copia completa más incrementales. Una clave que se eliminó y luego se recreó antes de la copia está tanto en los archivos de datos como en el archivo de tombstones; la restauración la conserva, con la misma regla de marcas de tiempo que aplica una consolidación (consulte [Consolidaciones](#rollups)). La regla compara la marca de tiempo de la fila tal como está registrada en los archivos de datos de esa copia, así que necesita que la tabla de la clave esté en la copia. La mayoría de los almacenes registran una eliminación justo antes de llevarla a cabo. Una fila actualizada entre ambos momentos, y leída por la copia de seguridad antes de ser eliminada, tiene una marca de tiempo posterior a la de la eliminación, así que cuenta como recreada y se restaura aunque el origen ya no la tenga. Restaurar la siguiente incremental normalmente la quita. Puede que no lo haga cuando el almacén registra también sus escrituras (consulte [Incrementales basadas en el registro de cambios](#change-log-driven-incrementals)), porque la entrada de la actualización puede reemplazar a la de la eliminación en el registro de cambios; y una consolidación de la cadena conserva la fila hasta la siguiente copia completa. La restauración mantiene en memoria las claves eliminadas mientras se ejecuta, unos 220 MB por cada millón de ellas. Las copias completas no llevan archivo de tombstones. Al restaurar una copia completa seguida de incrementales, aplíquelas de la más antigua a la más reciente para que una recreación posterior llegue después de una eliminación anterior. El hash del archivo de tombstones se verifica con el manifiesto, igual que los archivos de datos, y en una copia cifrada se cifra igual que ellos.

Las versiones anteriores escribían en texto plano el archivo de tombstones de una incremental cifrada. Un archivo así se acepta cuando coincide con el hash del manifiesto y el manifiesto está autenticado (`ManifestKey` proporcionada y su MAC verificado), y se notifica como aviso (`RestoreOptions.OnWarning`, `MergeService.OnWarning`, `RollupService.OnWarning`; la salida de error estándar si no se define). Sin un manifiesto autenticado el hash no demuestra nada, ya que quien pueda escribir en el destino de las copias puede reescribir ambos. La restauración lo rechaza entonces antes de cambiar nada, salvo que se defina `RestoreOptions.AllowUnencrypted` (`--allow-unencrypted`), en cuyo caso aplica el archivo con un aviso. Esa opción también acepta una copia que no está cifrada en absoluto, así que defínala solo para una copia que sepa que es antigua. El `AllowUnencrypted` de una combinación o consolidación es solo para una entrada que no está cifrada en absoluto, no para este archivo: proporcione la clave del manifiesto o tome una copia completa nueva. Un archivo de datos de una copia cifrada nunca se acepta en texto plano.

### Conservación exacta de los tipos {#exact-type-round-trip}

Las filas escritas con el marcador de formato `"@v"` llevan anotaciones de tipo EDM explícitas, de modo que la restauración reconstruye exactamente los tipos de columna originales (`Int64`, `Guid`, `Binary`, `DateTime`, `Double`); una cadena sin anotación se restaura como cadena. Los archivos de copia de seguridad heredados sin el marcador recurren a una deducción basada en la forma, que se mantiene solo para que las copias antiguas sigan siendo restaurables (la deducción puede asignar un tipo erróneo a columnas de cadena con forma de GUID o de fecha).

### Códigos de salida {#exit-codes}

| Código | Significado |
|---|---|
| `0` | Éxito |
| `1` | Error (faltan argumentos, entrada no válida) |
| `2` | Éxito parcial (algunas entidades tuvieron errores) |

### Un host con sus propias tablas: `KnownTables` {#a-host-with-its-own-tables-knowntables}

`BackupOptions.KnownTables` y `RestoreOptions.KnownTables` (ambas `string[]?`; null significa `BackupDefaults.Tables`) declaran el conjunto de tablas que es legítimo que nombre una copia de seguridad de su despliegue. Un host que almacena sus propios datos junto a los de Authagonal y copia ambos en una sola copia de seguridad debe establecerlo; de lo contrario, toda copia de seguridad que nombre esas tablas se rechaza de entrada (`BackupService.cs:48`) y toda restauración rechaza la copia de seguridad (`RestoreService.cs:17,167`).

- El host declara el conjunto de antemano. Nunca se deriva de la copia de seguridad, y ahí está la clave: una copia de seguridad no puede elegir qué tablas escribe una restauración.
- Pase el **mismo** conjunto a ambas opciones. Una copia de seguridad hecha con un conjunto más amplio solo se restaura mediante una restauración que declare ese mismo conjunto.

### Restaurar una copia completa y sus incrementales {#restoring-a-full-backup-and-its-incrementals}

Una ejecución de restauración toma una sola copia de seguridad. El orden de las ejecuciones separadas es responsabilidad suya: primero la completa y después cada incremental posterior, de la más antigua a la más reciente. Una restauración no puede saber que una ejecución se omitió, se repitió o se hizo fuera de orden, y nada puede saber que falta la última incremental. Para que se compruebe una cadena, combínela primero y restaure la copia combinada (véase [Qué comprueba una combinación](#what-a-merge-checks)). Una restauración sí avisa (`RestoreOptions.OnWarning`; la salida de error estándar si no se define) cuando el manifiesto nombra un id distinto de aquel con el que se leyó, como en el caso de un directorio de copia duplicado o renombrado, y no la rechaza por ello. La herramienta de restauración toma el id de la última parte de `--input`, por lo que un enlace como `latest`, o un volumen montado con otro nombre, produce ese aviso con una copia que está perfectamente bien.

## Uso de la biblioteca {#using-the-library}

El paquete NuGet `Authagonal.Backup` expone las mismas operaciones mediante código, para servicios en segundo plano u orquestación personalizada:

| Tipo | Propósito |
|---|---|
| `BackupService` | Ejecuta una copia completa o incremental contra un `TableServiceClient` y escribe en un `IBackupTarget` |
| `RestoreService` | Verifica los hashes y vuelve a escribir una copia de seguridad en Table Storage |
| `MergeService` | Transmite una copia completa más las incrementales (y sus tombstones) en una única vista del estado actual |
| `RollupService` | Integra las incrementales en una copia completa nueva y, opcionalmente, elimina las de entrada |
| `BackupOptions` / `RestoreOptions` | Configuración por ejecución |
| `BackupDefaults` | Lista de tablas predeterminada y ajustes preestablecidos del registro de cambios |
| `IBackupSource` / `IBackupTarget` | Abstracciones de almacenamiento; `FileSystemBackupSource` / `FileSystemBackupTarget` son las implementaciones integradas. Implemente `IBackupTarget` para escribir en Blob Storage o en otro lugar. |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### Incrementales basadas en el registro de cambios {#change-log-driven-incrementals}

Azure Table Storage solo indexa `PartitionKey` y `RowKey`, por lo que una copia incremental filtrada por `Timestamp` sigue siendo un escaneo completo de cada tabla. Para evitarlo, los almacenes de Authagonal registran cada mutación en un registro de cambios mediante el punto de extensión `IChangeWriter` (`Authagonal.Core`), implementado para Azure por `TableChangeWriter` (`Authagonal.AzureProvider`). Es una única tabla física, que se sigue llamando `Tombstones`: PK = el nombre lógico de la tabla, RK = `"{pk}|{rk}"`, una columna `Op` con `"U"` (inserción o actualización) o `"D"` (eliminación), y las columnas de referencia `OrigPK`/`OrigRK` (un `|` dentro de la PartitionKey original hace ambigua la división de la RowKey compuesta, por lo que el lector de la copia de seguridad confía en las columnas y solo recurre a la división en las filas heredadas). Cada clave tiene una sola fila (inserción con reemplazo), así que prevalece la última operación de una ventana de copia de seguridad.

Con la vía del registro de cambios habilitada, una copia incremental enumera las entradas `Op = "U"` del registro de cambios de una tabla desde la marca de agua y lee de forma puntual cada fila viva en lugar de escanear la tabla. La función es **opcional y está desactivada por defecto**: `BackupOptions.ChangeLoggedTables` null o vacío significa que todas las tablas siguen por la vía del escaneo, de modo que el mecanismo se distribuye inactivo hasta que se active deliberadamente (un despliegue no puede perder sin aviso filas modificadas por código anterior a la captura). Dos ajustes preestablecidos:

| Ajuste preestablecido | Contenido |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | Las tablas cuyas escrituras captura por completo el registro de cambios: `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `ScimGroupRoleMappings`, `ProvisioningApps`, `OwedCompensations`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | El mismo conjunto más `Users`. Las escrituras del estado de inicio de sesión de Users no se capturan deliberadamente (ruta crítica, poco valor), por lo que este ajuste **solo es seguro si también ejecuta el escaneo completo de red de seguridad descrito abajo** |

La propiedad `ChangeLogTables` del manifiesto indica qué tablas leyó una ejecución mediante el registro de cambios; null o vacío significa que la ejecución tuvo cobertura de escaneo completo (una copia completa, una incremental por escaneo simple o un escaneo de red de seguridad).

### Escaneo completo como red de seguridad {#full-scan-backstop}

Como la captura del registro de cambios puede perder escrituras (campos de estado de inicio de sesión, escritores que no pasan por el almacén, pods que ejecutan código anterior a la captura durante un despliegue), combine las incrementales basadas en el registro de cambios con un nuevo escaneo completo periódico. Establezca `BackupOptions.WatermarkOverride` en la marca de tiempo del último escaneo con cobertura completa y deje `ChangeLoggedTables` sin establecer en esa ejecución: la incremental filtra entonces por `Timestamp` en toda la ventana desde ese escaneo y recoge todo lo que el registro de cambios nunca capturó. Un escaneo de red de seguridad diario junto a incrementales horarias basadas en el registro de cambios es una cadencia razonable. Las eliminaciones son la única clase de mutación sin autorreparación (un escaneo de filas vivas no puede ver una fila que ya no está), y por eso los almacenes escriben el tombstone de eliminación **antes** de eliminar la fila de datos.

**Un escaneo de red de seguridad no sustituye a las incrementales anteriores a él.** Una vez purgado el registro de cambios, no deje ninguna de ellas fuera de la cadena, ni por las eliminaciones ni por el estado de inicio de sesión. Un escaneo de red de seguridad lee las filas que existen cuando se ejecuta, de modo que de las eliminaciones anteriores solo contiene aquellas cuyas entradas siguen en el registro de cambios, y del estado de inicio de sesión anterior solo lo escrito desde su `Watermark`. Cuando el escaneo se remonta lo suficiente, una combinación lo acepta sin la incremental que lo precede, y una fila eliminada antes de la purga reaparece.

Todos los filtros incrementales, incluido el de red de seguridad, restan `BackupDefaults.WatermarkSkewMargin` (5 minutos) de la marca de agua; quienes purguen el registro de cambios después de una copia de seguridad deben acotar la purga con el mismo margen o eliminarán filas que la siguiente ejecución todavía necesita.

### Consolidaciones {#rollups}

`RollupService.RollupAsync` combina una copia completa y sus incrementales en una nueva copia completa; `RollupAndCleanAsync` además elimina después las de entrada. El parámetro opcional `newBackupId` da nombre al resultado (null deriva un id de marca de tiempo); una instantánea que se conserva de forma especial (por ejemplo, una consolidación semanal) debe pasar aquí su id, ya que la retención basada en id lista los ids físicos de las copias de seguridad, no los manifiestos.

Una consolidación a la que se le da un id de copia de seguridad sin manifiesto y sin archivos, completa o incremental, se rechaza como no encontrada antes de que se escriba o se elimine nada. Una a la que se le da una incremental como copia completa se rechaza del mismo modo.

Una consolidación rechaza un archivo que su manifiesto no enumera, como hace la restauración, antes de escribir nada. Esto se aplica a un archivo de datos cuando el manifiesto registra hashes de archivo, registra una copia que no capturó nada o se verificó con una `manifestKey`, y a un archivo `_tombstones` solo con una `manifestKey`: las incrementales antiguas no registraban ningún hash para él. Un archivo de datos es lo que la restauración toma por tal, cualquier archivo que no empiece por `_` y que tenga un nombre antes de su extensión, así que un `README.md` o un `Users.jsonl.bak` sueltos se rechazan. Una copia sin hashes y sin `manifestKey` puede contener archivos de datos no listados, pero cada uno debe llamarse `{table}.jsonl` o `{table}.jsonl.gz` para una tabla del conjunto de copia o de un manifiesto de origen. Cuando existen ambos para una tabla, una consolidación lee solo el `.jsonl.gz`.

Durante una combinación, y al restaurar una incremental, los tombstones se aplican según el orden temporal: una eliminación quita una fila capturada solo cuando el `Timestamp` de la fila no es posterior al `DeletedAt` del tombstone (las marcas de tiempo iguales eliminan). Una clave eliminada al principio de la ventana y recreada después tiene tanto un tombstone como una captura viva, y la fila recreada sobrevive a la consolidación. Los tombstones heredados sin `DeletedAt` eliminan incondicionalmente.

### Qué comprueba una combinación {#what-a-merge-checks}

`MergeService` y `RollupService` toman una copia completa y después sus incrementales. Antes de escribir nada comprueban los manifiestos:

- cada entrada tiene un manifiesto que nombra el id con el que se leyó, y ningún id aparece dos veces;
- la primera entrada es una copia completa y todas las posteriores son incrementales;
- todas las entradas se tomaron con el mismo prefijo de tabla, cuando los manifiestos lo registran. Los archivos escritos por versiones anteriores no lo hacen: en esos, una combinación avisa cuando las incrementales nombran copias completas distintas en `ParentBackupId`;
- todas las entradas se leyeron de la misma cuenta de almacenamiento, por la misma dirección, cuando los manifiestos lo registran (`Source`, un resumen del punto de conexión de la cuenta y del prefijo de tabla; una copia combinada lleva el de su completa). El esquema, un puerto predeterminado, las mayúsculas y un token SAS no suponen ninguna diferencia. Una cuenta que se ha trasladado, o a la que ahora se llega por otra dirección, necesita una nueva copia completa;
- cada incremental cubre todas las tablas que enumera la copia completa, y todas aquellas de las que una incremental anterior a ella contiene filas. Una tomada con un `Tables` más reducido no dice nada sobre los cambios en las demás tablas. Una tabla que se haya eliminado del almacenamiento desde entonces falta del mismo modo, ya que una ejecución omite una tabla que no existe: tome una copia completa nueva. Una tabla con registro de cambios (véase [Incrementales basadas en el registro de cambios](#change-log-driven-incrementals)) es distinta: una incremental sigue enumerando una eliminada, sin filas, y no se rechaza. Tampoco se rechaza una tabla borrada y vuelta a crear entre dos copias. En ambos casos las filas antiguas permanecen en la fusión: tome una copia completa nueva;
- a ninguna incremental se le pidió leer una tabla que no se pidió a la copia completa, ni dejó de pedírsele leer una que sí se le pidió. Una ejecución anota en `RequestedTables` la lista que recibió, exista o no cada tabla, con `SigningKeys` solo cuando `IncludeSigningKeys` está activado. La copia completa no tiene nada de una tabla que no se le pidió, de modo que se perderían las filas que ya estaban antes de que empiecen los cambios de la incremental. Una incremental a la que se pidieron menos tablas también se rechaza, porque puede ocupar el lugar de una incremental que falte en esta cadena. Eso no la convierte en parte de otra cadena: `IncludeSigningKeys` no forma parte del ámbito del `Watermark`, así que, tras desactivarlo, la siguiente incremental continúa el mismo `Watermark`. Tome una copia completa nueva y deje una incremental así fuera de la lista solo si pertenece a una cadena con su propia copia completa. En otro caso, la siguiente incremental parte de su `Watermark`: si aquella figura en la lista, la combinación la rechaza por el hueco, y si no hay ninguna, nada en los manifiestos muestra que faltan cambios. Las programaciones que solo difieren en `IncludeSigningKeys` comparten un `Watermark`, así que manténgalas en directorios separados. Una tabla que se pidió a ambas y se creó después de la copia completa es válida;
- ninguna entrada enumera una tabla que una anterior tenga con otras mayúsculas o minúsculas (`users` después de `Users`): una combinación las trataría como dos tablas, y un borrado registrado en una podría no alcanzar las filas guardadas en la otra. Haga una nueva copia completa y mantenga la misma grafía en `--tables` en cada ejecución;
- las incrementales aparecen de la más antigua a la más reciente, según `BackupTimestamp`;
- cada incremental anota un `Watermark`, que es hasta dónde se remontan sus cambios, y no falta nada en medio: no es posterior al `BackupTimestamp` de la anterior (que sea anterior es normal, como en un escaneo de red de seguridad);
- la primera incremental no se tomó antes de los datos que contiene la completa, y no deja ningún hueco después de ellos.

Un `ParentBackupId` distinto no se rechaza, porque una consolidación no cambia lo que nombran las incrementales posteriores, y una incremental que empieza mientras se está ejecutando una copia completa nombra la completa anterior a esta. Una copia hecha por una versión anterior no registra `Source` y no se compara, así que una cadena de esas copias no se distingue de una con el mismo prefijo tomada de otra cuenta de almacenamiento: guárdelas en almacenes separados, con claves de manifiesto separadas. No es posible detectar que falta la última incremental.

Las comprobaciones de orden y de huecos comparan el tiempo que cubre cada copia, no lo que leyó. Cuando dos ejecuciones se solapan, o una ejecución falla después de escribir su manifiesto, dos copias pueden cubrir el mismo tiempo, y la pérdida de una de ellas puede pasar inadvertida. Si la perdida era el único escaneo completo de `Users` de ese tiempo y la otra leyó `Users` del registro de cambios, el estado de inicio de sesión escrito entonces, que una ejecución basada en el registro de cambios no contiene (vea [Escaneo completo como red de seguridad](#full-scan-backstop)), falta sin ningún aviso. No deje que las ejecuciones de una misma cadena se solapen, y dé a cada programación su propio directorio o prefijo de tabla.

Cuando la copia completa anota `RequestedTables`, una incremental tomada después de que cambie el conjunto de tablas no puede fusionarse sobre ella: tras una actualización que añade una tabla al conjunto predeterminado, tras añadir o quitar una tabla de `Tables`, o tras activar o desactivar `IncludeSigningKeys`. Tome una copia completa nueva. Con el destino de sistema de archivos, una lista `Tables` que no se haya ejecutado antes allí inicia normalmente por sí sola una copia completa nueva, porque el `Watermark` se guarda por prefijo de tabla y lista. No lo hace cuando el directorio contiene un `.lastbackup` sin ámbito, escrito por ejecuciones sin prefijo de tabla ni lista: una ejecución sin `Watermark` propio recurre a él, tenga o no el host prefijo de tabla, y toma una incremental. Una incremental con menos tablas que su copia completa procede, en cambio, de desactivar `IncludeSigningKeys`, de dar una lista `Tables` a un host que venía ejecutando el conjunto predeterminado cuando se aplica ese recurso, de que una tabla salga del conjunto predeterminado, de un destino que ignora el ámbito del `Watermark`, o de `WatermarkOverride`. Una copia completa tomada por una versión anterior no anota ninguna lista: sobre ella, una incremental con más tablas se fusiona con un aviso, y una a la que le falta una tabla que la copia completa enumera se sigue rechazando. `BackupService` avisa mediante `OnWarning` cuando una incremental lee una tabla que no se pidió a la copia completa a la que sigue, o no lee una que sí se le pidió (o, si esa copia no anota ninguna lista, una que contiene), para que se pueda tomar una copia completa nueva antes de que una fusión rechace las dos. Lo hace siempre que pueda leer el manifiesto de esa copia: mediante `ChainSource`, o mediante el destino si este es también un origen. La herramienta de copia de seguridad lo hace. Cuando una consolidación ha borrado esa copia completa, solo avisa si ninguna copia completa presente encaja, contando las del mismo prefijo de tabla y la misma cuenta de almacenamiento y las que no anotan ninguno de los dos, como las escribieron las versiones anteriores. El aviso nombra una copia completa solo si esta anota el prefijo de tabla y la cuenta de almacenamiento de la propia ejecución. Un directorio puede contener copias de otros hosts, así que de cualquier otra copia completa no da el nombre y dice por qué. Una copia completa con lista encaja si se le pidieron las mismas tablas. Una sin lista encaja si no contiene nada que la incremental no lea y sus datos no terminan antes del momento en que se tomó la copia de la que parte. Una así puede ser de otra cadena, dejada por una versión anterior, y entonces no se dice nada aunque una combinación rechace la incremental con su propia copia completa.

Una copia fusionada o consolidada anota los `RequestedTables` de su copia completa, no lo que se pidió a sus incrementales. Las copias hechas por versiones anteriores no anotan ninguno, y una cadena en la que a alguna entrada le falte se fusiona con un aviso. Cuando la copia completa lo anota, se sigue comprobando que ninguna incremental tenga tablas de más, por su propia lista o, en su defecto, por las tablas que enumera, y que no tenga de menos solo cuando anota una lista. Cuando la completa no lo anota, no se rechaza nada por este motivo, ya que una tabla que no enumera quizá simplemente no existía. Lo que una fusión o consolidación advirtió no queda anotado en su resultado: una consolidación que avisó al hacerse no dice nada cuando después se fusiona o se restaura sola, así que lea sus avisos en ese momento.

El `Watermark` solo es seguro para las tablas que enumera la copia completa. Para una que aparece por primera vez después de la copia completa, una incremental a la que no se le pidió podría ocupar el lugar de una que falta a la que sí; la comparación de las tablas pedidas solo lo impide cuando tanto la copia completa como la incremental anotan una lista.

Hay dos clases de entradas que se rechazan y que pueden dejarse fuera de la lista. Una copia sin manifiesto no terminó: el manifiesto se escribe al final, y la marca de agua solo avanza después, así que la siguiente incremental cubre la misma ventana. Un host que construya su lista a partir de los ids del almacén tiene que omitirlas, o todas las consolidaciones posteriores se rechazarán. Y una incremental que empezó justo antes de la copia completa detrás de la cual aparece: la completa y la siguiente incremental contienen todo lo que ella contiene. Los ids tienen precisión de segundos y ordenan la completa primero, así que esto ocurre cuando ambas están programadas para el mismo instante. Esto no vale para una consolidación: una incremental rechazada por ser anterior a los datos de esta puede contener cambios que a la consolidación le faltan.

Una copia completa tomada entre dos incrementales desplaza la marca de agua, por lo que una cadena no puede pasar de ella: lo que cambió entre la última incremental anterior a esa completa y la propia completa no está en ninguna incremental. Empiece la siguiente combinación desde la completa más reciente.

Una copia combinada o consolidada registra en `Watermark` dónde terminan sus datos. Las consolidaciones hechas por versiones anteriores no lo hacían: se considera que una de ellas contiene datos hasta el momento en que se escribió, así que una incremental tomada antes se rechaza, y no se detecta una que falte entre la última entrada de la consolidación y ese momento.

Para una cadena que haya comprobado a mano, `AllowUncheckedChain` (en ambos servicios, desactivado por defecto) mantiene solo la primera de estas comprobaciones y el rechazo de una incremental pasada como copia completa, e informa de cada uso mediante `OnWarning`. Con ello se omiten las comprobaciones de los modos de las entradas, del prefijo de tabla, de `Source`, de las tablas cubiertas y pedidas, de las mayúsculas y minúsculas de los nombres de tabla, del orden y de los huecos. No se omite el rechazo de una entrada sin cifrar.

Las comprobaciones solo son tan buenas como los manifiestos. Pase la clave de manifiesto (`manifestKey`; `MergeToCallbackAsync` tiene una sobrecarga que la admite) para que cada uno se autentique antes; sin ella, un manifiesto se toma tal como se encuentra.

Con una `encryptionKey`, todas las entradas deben estar cifradas. Una cuyo manifiesto no registre ninguna clave de contenido se rechaza antes de escribir o eliminar nada, igual que la rechaza una restauración. Para archivos anteriores al cifrado de copias, active `AllowUnencrypted` (en ambos servicios, desactivado por defecto): cada entrada así se notifica mediante `OnWarning`, y lo que se escribe queda cifrado. Una consolidación cuyas entradas se remontan a antes de activar el cifrado lo necesita.

Una combinación o consolidación no sobrescribe ninguna de sus entradas: un id de salida igual al de una entrada, sin distinguir mayúsculas y minúsculas, se rechaza antes de escribir nada, tanto si se pasó como `newBackupId` como si se derivó de la hora (`RollupService` espera al segundo siguiente en lugar de derivar el id de una entrada). Una copia que ya exista bajo el id de salida y no sea una entrada se sigue sobrescribiendo: los archivos con el mismo nombre se reemplazan y cualquier otro archivo se queda donde está, sin figurar en el nuevo manifiesto.

`RollupAndCleanAsync` elimina las entradas solo después de haber releído la copia nueva y haberla contrastado con su manifiesto: los hashes de los archivos, que no haya ningún archivo de datos o de tombstones sin listar, y el MAC cuando se proporciona una clave de manifiesto. Lee a través del origen; si el destino es otro almacén, establezca `RollupService.VerifySource` en un origen sobre él.

## Docker {#docker}

La herramienta de copia de seguridad incluye un Dockerfile (`tools/Authagonal.Backup/Dockerfile`) para ejecutarla en CI o sin instalar el SDK de .NET:

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

La herramienta de restauración no tiene imagen; ejecútela con el SDK de .NET (`dotnet run --project tools/Authagonal.Restore`).

## Programar copias de seguridad {#scheduling-backups}

Para el uso en producción, ejecute la herramienta de copia de seguridad de forma programada (por ejemplo, una copia completa diaria + incrementales cada hora):

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

Los hosts que integran la biblioteca suelen ejecutar incrementales cada hora con la vía del registro de cambios activada, un escaneo completo diario de red de seguridad y consolidaciones periódicas para acotar la cadena de incrementales.

Para conocer el diseño en el que se basan estas copias de seguridad, consulte [Copia de seguridad de Azure Table Storage: un enfoque práctico](whitepaper-table-storage-backup).

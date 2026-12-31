---
layout: default
title: SSO de autoservicio
locale: es
---

# Incorporación con SSO de autoservicio

Una vez que ha [federado una conexión](oidc-federation) con el IdP de un cliente, la siguiente
pregunta es: **¿qué ocurre cuando aparece alguien que nunca ha iniciado sesión?** Authagonal le ofrece
tres posturas ante ese usuario desconocido, de la más estricta a la más abierta (rechazar a todo usuario desconocido, exigir contexto
de invitación o aprovisionar automáticamente desde un dominio permitido), además de los controles para evitar que un IdP *externo* se convierta
en un arma contra usted mismo. Las dos primeras se tratan juntas en la postura 1, y la tercera en la postura 2. Esta guía trata de elegir y configurar la postura que quiera.

Todo ello es configuración por conexión: las secciones de configuración `OidcProviders` y `SamlProviders`, los
`OidcProviderConfig` / `SamlProviderConfig` almacenados y la API de administración. Los ajustes relevantes:

| Ajuste | Efecto | Protocolos |
|---|---|---|
| `JitProvisioningEnabled` | ¿Se puede crear un usuario desconocido? | OIDC, SAML |
| `ProvisioningAttributeParams` | Exige *contexto de invitación* en la solicitud antes de crearlo. | OIDC, SAML |
| `AllowUninvitedJit` | Permite la creación de autoservicio **sin** invitación (etiquetada con la conexión). | OIDC, SAML |
| `IsExternalConnection` | Marca un IdP de terceros para que no se puedan aplicar los indicadores reservados a conexiones propias. | Solo OIDC |
| `InteractionPath` | Muestra una página de la aplicación de inicio de sesión (nombre, condiciones) *antes* de federar. | Solo OIDC |

Importa dónde se puede establecer cada uno, porque la API de administración no los expone todos:

- **Carga desde la configuración (`OidcProviders`, `SamlProviders`):** todos los ajustes anteriores que existen para el protocolo. Las
  conexiones cargadas desde la configuración se vuelven a aplicar desde la configuración en cada arranque, así que en una conexión cargada desde la configuración
  `JitProvisioningEnabled` y `AllowUninvitedJit` proceden de la configuración, no de lo último que se haya almacenado.
- **API de administración de SAML** (`POST` / `PUT /api/v1/saml/connections`): `JitProvisioningEnabled`,
  `ProvisioningAttributeParams` y `AllowUninvitedJit`.
- **API de administración de OIDC** (`POST /api/v1/oidc/connections`): `JitProvisioningEnabled` e `InteractionPath`
  (que debe empezar por `/`). En OIDC, `ProvisioningAttributeParams`, `AllowUninvitedJit` e `IsExternalConnection`
  solo se pueden cargar desde la configuración, y la ruta de actualización de OIDC no cambia ninguno de ellos. Consulte
  [API de administración](admin-api) y [Federación OIDC](oidc-federation).

## Postura 1: solo por invitación (rechazar a quien no está invitado) {#posture-1-invite-only-reject-the-uninvited}

Es el valor por defecto. Con `JitProvisioningEnabled: false`, un usuario de SSO desconocido se rechaza directamente
(`access_denied`, "contact your administrator"), que es lo que quiere cuando todo usuario debe crearlo antes
un administrador o SCIM.

Si quiere JIT pero *solo* cuando hay una invitación, active JIT **y** declare
`ProvisioningAttributeParams`. Estos nombran los parámetros de consulta de `/authorize` de la lista blanca que llevan el contexto
de invitación (p. ej., `acceptKind`, `acceptToken`). Un usuario desconocido solo se aprovisiona cuando al menos uno de esos
parámetros ha llegado realmente con un valor; un inicio de sesión SSO sin invitación se rechaza con `access_denied`
("This login requires an invitation"), de modo que un inicio de sesión fortuito no puede autoaprovisionar sin aviso una cuenta u organización nueva.
Los parámetros se leen de la consulta de la URL `/authorize` a la que vuelve el usuario (el `RelayState` en
SAML); OIDC recurre además a la consulta de la propia solicitud de callback.

```json
{
  "OidcProviders": [
    {
      "ConnectionId": "acme-entra",
      "ConnectionName": "Acme (Entra)",
      "MetadataLocation": "https://login.microsoftonline.com/<tenant>/v2.0/.well-known/openid-configuration",
      "ClientId": "…", "ClientSecret": "…",
      "AllowedDomains": ["acme.com"],
      "JitProvisioningEnabled": true,
      "ProvisioningAttributeParams": ["acceptKind", "acceptToken"]
    }
  ]
}
```

No hay que establecer ningún `RedirectUrl`: el `redirect_uri` del callback se deriva en cada solicitud como
`{issuer}/oidc/callback`, así que registre ese URI en el IdP de origen. Un `RedirectUrl` indicado en la configuración se ignora.

Los parámetros capturados se guardan en los `CustomAttributes` del usuario JIT y llegan a su
[manejador `Try` de aprovisionamiento](provisioning), que es el verdadero control sobre los *valores* (p. ej.,
«¿corresponde este token de invitación a este correo?»). Authagonal captura las claves de la lista blanca; su aprovisionador decide
si son válidas. Si `Try` responde `approved: false`, el usuario recién creado se elimina y el navegador recibe
`400 provisioning_rejected`.

## Postura 2: autoservicio (aprovisionar automáticamente a un usuario de un dominio permitido) {#posture-2-self-service-auto-provision-an-allowed-domain-user}

Para que «cualquier empleado de un cliente pueda simplemente iniciar sesión y obtener una cuenta», establezca `AllowUninvitedJit: true`. Ahora un
usuario desconocido de un **dominio permitido** se aprovisiona incluso sin contexto de invitación, y Authagonal lo etiqueta
con la conexión por la que llegó, para que su aprovisionador pueda ubicarlo en el inquilino correcto en lugar de
crear uno nuevo. La comprobación del dominio solo se aplica cuando `AllowedDomains` no está vacío: una conexión que
no indica ningún dominio acepta cualquier dominio que afirme su IdP, así que indíquelos en todas las conexiones de autoservicio.

```json
{
  "ConnectionId": "acme-entra",
  "AllowedDomains": ["acme.com"],
  "JitProvisioningEnabled": true,
  "ProvisioningAttributeParams": ["acceptKind", "acceptToken"],
  "AllowUninvitedJit": true
}
```

La etiqueta llega como atributo personalizado `federated_connection`. Su valor es el `ConnectionName` de la conexión
(no su `ConnectionId`), y solo se escribe cuando el usuario se creó sin contexto de invitación, de modo que un
usuario invitado lleva en su lugar los parámetros capturados. Su manejador `Try` se bifurca según ella:

```javascript
app.post('/provisioning/try', async (req, res) => {
  const { userId, email, customAttributes } = req.body;

  if (customAttributes?.acceptToken) {
    // Invited: validate the invite and add them to that org.
    const org = await validateInvite(customAttributes.acceptToken, email);
    if (!org) return res.json({ approved: false, reason: 'Invalid invite' });
    stage(userId, { orgId: org.id, role: customAttributes.acceptKind ?? 'member' });
    return res.json({ approved: true, organizationId: org.id });
  }

  if (customAttributes?.federated_connection) {
    // Self-service: no invite, but they came through a known enterprise connection.
    const org = await orgForConnection(customAttributes.federated_connection);
    stage(userId, { orgId: org.id, role: 'member' });
    return res.json({ approved: true, organizationId: org.id });
  }

  return res.json({ approved: false, reason: 'No invite and no known connection' });
});
```

`AllowUninvitedJit` es opcional por conexión: una conexión que declara `ProvisioningAttributeParams` pero
**no** lo establece sigue siendo solo por invitación.

Antes de crear cualquier usuario desconocido se ejecutan tres comprobaciones más, sea cual sea la postura elegida:

- **El dominio no debe pertenecer a otra conexión.** Si el índice de dominios SSO encamina el dominio del correo del usuario
  a otra conexión, el inicio de sesión se rechaza con `access_denied` ("This email domain is
  managed by a different identity provider").
- **Solo OIDC: el IdP de origen debe haber verificado el correo.** Cuando el IdP de origen no indica `email_verified` como verdadero (leído del id_token o de la
  respuesta de userinfo cuando el correo procede de ahí), el inicio de sesión se
  rechaza con `access_denied`. Lo mismo ocurre cuando el id_token dice `email_verified: false` y no indica ningún correo, aunque userinfo aporte la dirección y diga que está verificada. Una aserción SAML no tiene ese indicador, así que SAML se apoya en `AllowedDomains`
  en su lugar.
- **El dominio no debe estar verificado por otra organización.** Consulte
  [Dominios que una organización ha verificado](#domains-an-organization-has-verified).

`federated_connection` es un nombre de atributo reservado. Nunca se emite en un token, el claim del id_token con ese nombre que envíe un IdP de origen OIDC
se descarta, y el registro anónimo de autoservicio no puede establecerlo, de modo que solo los callbacks de
SSO pueden afirmar por qué conexión llegó una cuenta.

## Dominios que una organización ha verificado {#domains-an-organization-has-verified}

Una organización que ha [verificado un dominio](organizations#domain-verification) lo posee, y ninguna conexión
responde por una dirección de ese dominio en nombre de una organización distinta. La regla es la misma para SAML y OIDC
y se aplica en un primer inicio de sesión federado, uno cuyo sujeto del IdP de origen todavía no está vinculado a una cuenta:

| Conexión | Adoptar una cuenta existente | Crear un usuario desconocido |
|---|---|---|
| Pertenece a la organización que verificó el dominio | permitido | confirmado |
| Pertenece a cualquier otra organización | rechazado | rechazado |
| De nivel de inquilino, `AllowedDomains` incluye el dominio | permitido | confirmado |
| De nivel de inquilino, sin `AllowedDomains` | rechazado | creado con `EmailConfirmed` false |

«Permitido» sigue dependiendo de las demás comprobaciones de esta página. Una adopción rechazada no elimina ninguno de los
inicios de sesión externos de la cuenta ni concede ninguna pertenencia. Un usuario creado sin confirmar no
[se une automáticamente a una organización](organizations#verified-domains-and-automatic-membership). Los dominios se
comparan completos y sin distinguir mayúsculas de minúsculas; un `acme.com` verificado no dice nada sobre `eu.acme.com`.

**Un dominio que ninguna organización ha verificado no está protegido por esta regla.** Las conexiones se evalúan entonces
según `AllowedDomains`, el índice de dominios SSO, para OIDC `email_verified` y, para la conexión propia de una organización,
[a quién pertenece la cuenta](#an-account-that-belongs-to-another-organization). Verifique un dominio para poseerlo.

OIDC tiene una regla más: un IdP de origen que informa `email_verified` como **false**, en el id_token o, cuando el
id_token trae la dirección sin el claim, en el endpoint userinfo, no puede adoptar una cuenta existente ni quitarle el
inicio de sesión de otra conexión, digan lo que digan los dominios de la conexión. Un IdP de origen que no envía ese
claim no se trata así.

La comprobación lee la lista completa de organizaciones. Se ejecuta en los primeros inicios de sesión federados y, en un inicio
de sesión posterior de una cuenta vinculada, para decidir si se registra como aceptada la dirección de la cuenta (véase
[Organizaciones](organizations)): cuando no consta ninguna aceptación para ella y el inicio de sesión la afirma. Ahí la
comprobación no rechaza a nadie, y si un almacén no se puede leer o escribir, el inicio de sesión continúa y no registra nada.
También se ejecuta para una cuenta vinculada cuya [dirección cambiada](scim#a-change-of-address) está sin demostrar. Ahí
decide si el inicio de sesión demuestra la dirección, y el que no lo hace se rechaza.
Si la lista no se puede leer, el dominio se trata como verificado por otra organización.
Una conexión de nivel de inquilino cuyo `AllowedDomains` incluye el dominio no necesita ninguna lista y no se ve afectada.

Salvo que un [cambio de dirección](scim#a-change-of-address) hecho por un directorio esté sin demostrar, una cuenta ya
vinculada al sujeto del IdP de origen no se vuelve a evaluar. Inicia sesión como antes, y a través de una
conexión limitada a una organización recibe una pertenencia activa a esa organización si no tiene ninguna fila (una fila
`suspended` sigue suspendida). Por lo tanto, verificar un dominio, o eliminar una pertenencia, no pone fin a un vínculo
creado antes. Para ponerle fin, desvincule la identidad
(`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`) o elimine la conexión. Para mantener a una
persona fuera de una organización mientras el vínculo se mantiene, suspenda la pertenencia en lugar de eliminarla.

### Una cuenta que pertenece a otra organización {#an-account-that-belongs-to-another-organization}

La conexión propia de una organización no adopta una cuenta existente que pertenezca a otra organización, salvo que la
organización de la conexión haya verificado el dominio de la dirección y esa reclamación no haya [caducado](organizations#re-checking-a-verified-domain). Una cuenta pertenece a otra organización cuando
tiene en ella una pertenencia `active`, `suspended` o `invited`, o cuando su etiqueta `organizationId` es cualquier cosa distinta
del id de esta organización o del valor heredado que la nombra (el valor a partir del cual se creó en el
[backfill](organizations#backfill), o su nombre para mostrar si no se registró tal valor), responda o no alguna
organización a la etiqueta. Una invitación a la organización de la conexión no levanta esta regla. El inicio de sesión
se rechaza con `access_denied`, como arriba, y también cuando no se pueden leer las pertenencias. Una cuenta ya
vinculada a la conexión inicia sesión como antes, salvo que su [dirección cambiada](scim#a-change-of-address) esté sin
demostrar. Una conexión que no pertenece a ninguna organización no se ve afectada por esta regla.

Mientras la reclamación esté caducada, esto alcanza a los miembros de la propia organización: quien es miembro activo de
ella y de otra, y aún no ha iniciado sesión a través de la conexión, es rechazado. Cuando una
[regla de inicio de sesión](organizations#sign-in-rules) del dominio solo permite esa conexión, también se rechazan su
inicio de sesión con contraseña y su restablecimiento, así que no puede entrar hasta que se vuelva a encontrar el
registro o la cuenta se vincule a mano.
A un miembro de ambas cuya dirección ha cambiado un directorio se le rechaza también con un inicio de sesión que la
cuenta ya tiene, hasta que la dirección se [demuestre](scim#a-change-of-address) de otro modo.

Para que la conexión pueda adoptar una cuenta así, haga que su organización
[verifique el dominio](organizations#domain-verification). Un administrador también puede vincular una cuenta concreta a
mano ([`POST /api/v1/profile/{userId}/identities`](admin-api)). Un usuario con la sesión iniciada no puede añadir el vínculo.

## Adoptar una cuenta que nunca confirmó su correo {#adopting-an-account-that-never-confirmed-its-email}

Un inicio de sesión federado que se adjunta a una cuenta existente por correo la **adopta**. Si la dirección de la cuenta estaba
confirmada (`EmailConfirmed`), conserva todo lo que tenía. Si no lo estaba, o un directorio
[cambió la dirección](scim#a-change-of-address) y nadie ha demostrado la nueva, todo lo que antes permitía iniciar sesión en ella
deja de funcionar en el momento de la adopción, tanto para SAML como para OIDC y tanto para conexiones limitadas a una organización como para
las de vinculación automática:

- se eliminan la contraseña y cualquier contraseña pendiente de confirmación,
- se eliminan los factores MFA, las passkeys y los códigos de recuperación,
- se desvincula cualquier otro inicio de sesión externo, incluidos los que vinculó un administrador,
- se rota el sello de seguridad y se revocan todas las concesiones, los tokens de actualización y los tokens de acceso registrados.

La identidad federada se vincula solo después de que todo eso se haya completado; si algún paso falla, el inicio de
sesión falla y el siguiente vuelve a intentarlo. Una sesión de navegador emitida antes termina en su siguiente
comprobación del sello de seguridad (`Auth:SecurityStampRevalidationMinutes`, 30 por defecto). Hasta entonces ya se la
rechaza en `/connect/authorize`, en la aprobación de dispositivo y en el consentimiento. La cuenta queda entonces sin
contraseña, y el flujo de restablecimiento de contraseña no envía correo a una cuenta sin ella, así que su propietario
inicia sesión a través del proveedor de identidad. La adopción no marca por sí misma la dirección como confirmada. Si la dirección se confirma mientras ese primer inicio de sesión está en curso y antes de que empiece la eliminación, este falla sin eliminar ni vincular nada, y el siguiente adopta una cuenta confirmada. Una eliminación ya empezada se termina y la identidad se vincula; una contraseña puesta después de empezada se conserva.

**Una cuenta se adopta de este modo una sola vez.** La cuenta registra que ya se ha hecho, junto con la dirección para
la que se hizo, y un primer inicio de sesión posterior mediante otra conexión de confianza para esa dirección conserva
su contraseña, segundos factores y sesiones; si hay un factor registrado, se pide como en cualquier cuenta. Un vínculo
con otra conexión se sigue tratando como en cualquier cuenta: se elimina cuando la nueva conexión es la autoridad del
dominio y, en caso contrario, el inicio de sesión se rechaza. Una conexión es de confianza para una dirección cuando no
pertenece a ninguna organización o su organización ha verificado el dominio y esa reclamación no ha caducado.

- Cuando la conexión de una organización adopta una cuenta en un dominio que nadie ha verificado, o que su propia organización mantiene con una reclamación caducada, se recuerda solo para
  esa organización. Otra conexión de confianza sigue eliminando lo que la cuenta tenga.
- Tampoco se restablece una cuenta creada por una conexión que no pertenece a ninguna organización, en una dirección
  que esa conexión avala, y que nunca ha tenido contraseña. La creada en una dirección que la conexión no avala la
  restablece la siguiente conexión o directorio que sí la avale.
- Una cuenta preparada mediante autorregistro, o creada mediante la conexión de otra organización, se restablece.
- El registro se refiere a la dirección: si la cuenta pasa a otra dirección, deja de contar. Mientras un
  [cambio de dirección](scim#a-change-of-address) hecho por un directorio está sin demostrar, un vínculo por primera vez
  restablece la cuenta, conste lo que conste.
- [`POST /scim/v2/Users`](scim#adding-people) del directorio de una organización sigue la misma regla.

El registro es el atributo personalizado `authagonal:server_record_no_registration_can_write:federated_adoption` de la cuenta, que conservan los almacenes de
Azure Table, SQL y DynamoDB. Un host con su propio `IUserStore` tiene que persistir `CustomAttributes`. Solo el servidor
escribe atributos que empiezan por `authagonal:`. Las cuentas adoptadas o creadas por una versión anterior no llevan
registro, así que el siguiente vínculo por primera vez con una cuya dirección siga sin confirmar elimina, una vez, lo
que tenga. Tampoco se anota en una cuenta cuyos atributos
personalizados pasarían con él de 32 500 caracteres como JSON (24 000 en Azure Table con un cifrador de campos, y en todos los almacenes para una cuenta que crea la conexión): la cuenta se adopta o se crea, se registra una advertencia y el
siguiente vínculo por primera vez, mientras siga sin confirmar, vuelve a eliminar lo que tenga.

## Evitar que los IdP externos se vuelvan contra usted {#keep-external-idps-from-becoming-foot-guns}

Algunos indicadores de conexión OIDC son seguros en una conexión que controla **usted**, pero peligrosos en un IdP de terceros
cualquiera:

- **`UseUpstreamSubjectAsUserId`**: el IdP de origen elige el id del usuario local. En su propio proveedor de enlaces
  compartidos, eso mantiene alineados los ids; en el IdP de un cliente, permite que sea *él* quien elija sus ids de usuario.
- **`AutoLinkExistingByEmail`**: vincula un inicio de sesión federado a una cuenta local preexistente por correo,
  omitiendo la comprobación de titularidad del dominio. Con un buzón verificado y una conexión propia, no hay problema; en un IdP externo es una
  palanca para apropiarse de cuentas.

Marque las conexiones de terceros como **externas** y esos indicadores quedan neutralizados aunque estén establecidos:

```json
{
  "ConnectionId": "acme-entra",
  "IsExternalConnection": true,
  "UseUpstreamSubjectAsUserId": false,
  "AutoLinkExistingByEmail": false
}
```

`IsExternalConnection` vale `false` por defecto (conexión propia), de modo que las conexiones existentes no se ven afectadas. Establézcalo en
todas las conexiones OIDC que apunten al IdP de otra parte; así, una configuración errónea posterior no podrá entregar a ese IdP
el control sobre las identidades locales. Las conexiones SAML no tienen ninguno de estos indicadores, así que en ellas no hay nada que neutralizar.
(Vincular una identidad federada a una cuenta preexistente sigue exigiendo además que el
`AllowedDomains` de la conexión respalde el dominio del correo: consulte
[Federación OIDC: Seguridad](oidc-federation)).

## Recopilar algo antes de federar {#collect-something-before-federating}

A veces necesita mostrar al usuario una página **antes** de enviarlo al IdP: el nombre visible de un invitado, una
casilla de condiciones, un selector de plan. `InteractionPath` (solo en conexiones OIDC) nombra una ruta de la aplicación de inicio de sesión que se muestra
primero:

```json
{ "ConnectionId": "guest-link", "InteractionPath": "/guest" }
```

Cuando una solicitud `idp_hint={ConnectionId}` no autenticada llega a `/connect/authorize`, Authagonal redirige a
`{LoginAppUrl}{InteractionPath}?returnUrl=<authorize url>&connection={id}` en lugar de ir directamente al IdP
(`LoginAppUrl` vale `/login` por defecto, y la ruta debe empezar por `/`). La misma redirección se produce cuando
se desafía automáticamente la conexión única, o la que coincide por dominio, de una [organización](#organisation-scoped-connections),
y cuando `prompt=login` fuerza una nueva autenticación a través de un `idp_hint`. Su página recopila lo que necesita,
añade los valores a la consulta de la `returnUrl` (de donde los leen `PassthroughParams` /
`ProvisioningAttributeParams`) y continúa ella misma hacia `/oidc/{id}/login`. Una página que
decide que no hace falta ninguna interacción puede continuar de inmediato.

## Conexiones limitadas a una organización {#organisation-scoped-connections}

Todo lo anterior describe una conexión **de nivel de inquilino**: una que comparte todo el inquilino y cuyo
`AllowedDomains` reclama un dominio de correo para todas las pantallas de inicio de sesión que sirve el inquilino. Es la forma
correcta cuando federa con un cliente por inquilino. Es la forma incorrecta cuando un inquilino sirve a muchas
[organizaciones](organizations) cliente y cada una trae su propio IdP: dos clientes no pueden reclamar ambos
`contoso.com`, y el botón «Continuar con Contoso Entra» de un cliente no tiene nada que hacer en la
pantalla de inicio de sesión de otro.

Establezca `OrganizationId` en una conexión y pasará a pertenecer a esa organización (al crearla y, en SAML,
al actualizarla, mediante la API de administración; una organización inexistente da `400 unknown_organization`):

```json
{
  "ConnectionId": "acme-entra",
  "OrganizationId": "org_7f3a9c",
  "AllowedDomains": ["acme.com"],
  "JitProvisioningEnabled": true
}
```

Cambian tres cosas, y nada más.

**Solo se ofrece cuando esa organización está seleccionada.** Una conexión limitada a una organización nunca aparece en
la pantalla de inicio de sesión del propio inquilino ni se llega a ella desde una solicitud que no se ha resuelto a ninguna organización,
ni siquiera una cuyo `login_hint` coincida exactamente con sus dominios.

**Sus dominios solo se comparan dentro de esa organización.** Una conexión limitada a una organización deliberadamente
*no* se escribe en el índice de dominios SSO de todo el inquilino, de modo que un dominio se puede reclamar una vez a nivel de inquilino y
una vez por organización. Un segundo intento de reclamarlo dentro de una misma organización se sigue rechazando con `domain_claimed`,
en ambos protocolos, para que una dirección no pueda encaminarse a dos IdP de una organización. Trasladar una conexión
a una organización elimina sus filas del índice; devolverla (enviando `"organizationId": ""` al endpoint de actualización
de SAML) las vuelve a registrar. La ruta de actualización de OIDC no cambia el ámbito, así que el de una conexión OIDC se establece al crearla o
en la sección de configuración `OidcProviders`.

**Todo el que inicia sesión a través de ella es miembro de ella.** El ACS de SAML y el callback de OIDC asignan la
organización de la conexión como `org_id`, sustituyendo al `AuthUser.OrganizationId` propio de la cuenta (que
es un artefacto del aprovisionamiento descendente y no una afirmación sobre este inicio de sesión), y crean una
pertenencia activa si el usuario no tiene ninguna. Una pertenencia **invitada** se acepta: pasa a `active` y
conserva sus roles, quién invitó y cuándo se invitó, porque el propio IdP de la organización ya ha respaldado a la
persona. Cualquier otra pertenencia existente se deja tal cual: una fila `suspended` sigue suspendida, de modo que volver a iniciar sesión
no puede restablecer un acceso que un administrador revocó.

### A qué organización corresponde una solicitud, antes de que nadie inicie sesión {#which-organization-a-request-is-for-before-anyone-signs-in}

El descubrimiento del dominio de origen (home-realm discovery) tiene que responder a esto antes de que haya un usuario, así que se resuelve por separado del
[selector posterior a la autenticación](organizations#precedence) (aunque en el mismo orden):

1. El **parámetro `organization`** de la solicitud (un slug o un id).
2. **`OAuthClient.RestrictedToOrganizationIds`**, cuando contiene exactamente una entrada. Dos o más no son una
   selección: el cliente sirve a varias y la solicitud no nombró ninguna.
3. **`ITenantContext.OrganizationId`**: un host que fija una por solicitud, p. ej., un dominio personalizado
   por organización. `null` en todo despliegue de inquilino único.

La organización debe existir y estar habilitada, y la restricción del cliente debe permitirla. Cualquier otra cosa
se resuelve como *ninguna organización* y la solicitud continúa por la vía de todo el inquilino exactamente igual que antes. En
particular, un parámetro que nombra una organización a la que el cliente tiene vetado el acceso no se rechaza aquí:
el rechazo ya existe después de la autenticación (`access_denied`), y adelantarlo a la pantalla de inicio de sesión
cambiaría qué solicitudes puede distinguir quien llama sin autenticar.

### Qué hace `/connect/authorize` con ello {#what-connectauthorize-does-with-it}

Con una organización resuelta, y antes de cualquier regla de todo el inquilino:

- Un `idp_hint` que nombra una de **sus** conexiones va directamente a esa conexión. Eso incluye SAML, al que
  la vía de indicación de todo el inquilino (solo OIDC) no puede llegar. Una indicación que nombra cualquier otra cosa sigue de largo.
- **Exactamente una conexión y ningún `login_hint` que la contradiga** → directamente a ella. Una conexión que no indica
  dominios reclama toda la organización; una que indica dominios se sigue desafiando automáticamente, salvo que el
  dominio de la dirección indicada no figure entre ellos.
- **Varias conexiones** → el dominio del correo indicado elige entre ellas.
- **Ninguna coincidencia** → el comportamiento de `login_hint` y de la tarjeta de inicio de sesión de todo el inquilino, sin cambios.

Una [regla de inicio de sesión](organizations#sign-in-rules) que deja fuera una conexión también impide que las reglas de conexión única y de coincidencia de dominio la elijan, y la solicitud continúa como si ninguna hubiera coincidido: es la regla que abarca la dirección de `login_hint` o, sin ella, la de la propia organización. Un `idp_hint` se sigue como antes.

Una federación que falló y volvió con `error=` en la consulta devuelve ese error a la parte
de confianza en lugar de volver a federar, de modo que un desafío automático no puede entrar en bucle.

### Qué ve la aplicación de inicio de sesión {#what-the-login-app-sees}

`/api/auth/providers` y `/api/auth/sso-check` aceptan ambos un parámetro de consulta `organization` (y recurren
a `ITenantContext.OrganizationId`), resuelto con las mismas reglas. Con una organización:

- `providers` muestra primero las conexiones de botón de **esa organización** y después las del propio inquilino. Una conexión
  solo es un botón cuando no indica `AllowedDomains` (y, en OIDC, tiene `ShowOnLogin` activado); a las encaminadas por dominio
  se llega primero por el correo, a través de `sso-check`. Las conexiones limitadas a una organización se excluyen por completo de la lista
  cuando no se ha resuelto ninguna organización, y las conexiones de otras organizaciones nunca se muestran.
- `providers` incorpora **`autoChallenge`** cuando la organización tiene exactamente una conexión: un registro de
  proveedor completo (`connectionId`, `name`, `type`, `loginUrl`, `iconUrl`) de la conexión a la que la aplicación
  debe ir directamente, sin pasar por la tarjeta. Lleva el registro completo y no un simple id porque
  esa conexión puede estar encaminada por dominio u oculta y, por tanto, ausente de `providers`. En los demás casos el campo
  se omite, y es **orientativo**: `/connect/authorize` realiza el mismo desafío automático por su cuenta,
  así que una aplicación que lo ignore sigue llegando al mismo IdP.
- `sso-check` compara los dominios de las conexiones de la organización **antes** que el índice de todo el inquilino, y
  pasa a este cuando la organización no reclama nada para esa dirección. Una conexión única que no indica
  dominios reclama todas las direcciones.

### En la emisión de tokens {#at-token-issuance}

Una sesión establecida a través de una conexión limitada a una organización lleva esa organización como la fuente de
mayor prioridad después del valor que arrastra una actualización (por encima del parámetro `organization` y de la
restricción del cliente), porque es la única que se ha *demostrado*: el usuario se autenticó en un IdP que pertenece
exactamente a esa organización. Una solicitud que nombra otra se rechaza con `access_denied` en lugar de
emitirse discretamente para la otra. El `RequireMembershipForTokens` de la organización sigue aplicándose, y por eso
el callback crea la pertenencia.

## Relacionado {#related}

- [Organizaciones](organizations): los registros, las pertenencias, los claims y las reglas de selección.
- [Federación OIDC](oidc-federation): configurar la conexión y el modelo de seguridad.
- [Aprovisionamiento TCC](provisioning): el manejador `Try` al que llaman estos flujos.
- [Mantener sincronizadas las sesiones federadas](federated-sessions): revocar las sesiones locales cuando el IdP de origen lo hace.

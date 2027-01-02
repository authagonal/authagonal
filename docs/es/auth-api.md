---
layout: default
title: API de autenticación
locale: es
---

# API de autenticación

Estos endpoints dan servicio a la SPA de inicio de sesión. Usan autenticación por cookies (`SameSite=Lax`, `HttpOnly`).

Si está creando una interfaz de inicio de sesión personalizada, estos son los endpoints contra los que debe implementarla.

## Endpoints {#endpoints}

### Inicio de sesión {#login}

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**Éxito (200):** establece una cookie de autenticación y devuelve:

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

`mfaAvailable` es `true` cuando el `MfaPolicy` del cliente es `Enabled` pero el usuario todavía no se ha inscrito (la interfaz puede ofrecer la configuración); en ese caso también se incluye un campo `clientId`.

**MFA obligatoria (200):** si el usuario tiene MFA inscrita, **siempre** se le exige, independientemente del `MfaPolicy` del cliente solicitante (la MFA es una propiedad del usuario y de la sesión, no del cliente):

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

El cliente debe redirigir a una página de comprobación de MFA y llamar a `POST /api/auth/mfa/verify`.

**Configuración inicial de MFA obligatoria (200):** si `MfaPolicy` es `Required` y el usuario no tiene MFA inscrita, o bien, con cualquier política, si la cuenta tiene la MFA habilitada y ningún factor confirmado:

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

El cliente debe redirigir a una página de configuración inicial de MFA. El token de configuración inicial autentica al usuario ante los endpoints de configuración inicial de MFA mediante la cabecera `X-MFA-Setup-Token`. Un token de configuración inicial deja de poder cambiar los métodos de inicio de sesión en cuanto la cuenta tiene un factor: las llamadas de configuración inicial y de confirmación responden entonces `403 mfa_required`.

**Respuestas de error:**

| `error` | Estado | Descripción |
|---|---|---|
| `invalid_credentials` | 401 | Correo electrónico o contraseña incorrectos. Deliberadamente idéntica para correos electrónicos desconocidos (contra la enumeración). |
| `locked_out` | 423 | Demasiados intentos fallidos. Se incluye `retryAfter` (en segundos). |
| `account_disabled` | 403 | La cuenta está desactivada (solo se indica tras una contraseña correcta) |
| `address_changed` | 403 | Un directorio [cambió la dirección de la cuenta](scim#a-change-of-address) y nadie ha demostrado la nueva (solo se indica tras una contraseña correcta). `message` dice que se restablezca la contraseña |
| `email_not_confirmed` | 403 | El correo electrónico aún no se ha verificado (solo se indica tras una contraseña correcta) |
| `password_change_required` | 403 | La contraseña era correcta, pero el usuario debe cambiarla antes de obtener una sesión (solo se indica tras una contraseña correcta y tras cualquier paso de MFA). El cuerpo incluye `resetToken`, un token de restablecimiento de un solo uso. Véase más abajo. |
| `sso_required` | 409 | El dominio exige SSO. `redirectUrl` apunta al inicio de sesión de SSO. |
| `sign_in_method_not_allowed` | 403 | La organización del usuario no permite iniciar sesión con contraseña para este correo. La respuesta incluye además `allowedMethods` (véase [Rechazos por reglas de inicio de sesión](#sign-in-rule-refusals)). Se comprueba antes que la contraseña, así que también lo recibe una contraseña incorrecta. |
| `captcha_failed` | 400 | La verificación de Turnstile falló (solo cuando Turnstile está configurado; las solicitudes necesitan entonces un campo `turnstileToken`) |
| `email_required` | 400 | El campo de correo electrónico está vacío |
| `password_required` | 400 | El campo de contraseña está vacío |

**Cambio de contraseña obligatorio (403):** un inicio de sesión con contraseña no emite ninguna sesión a un usuario marcado para cambiar su contraseña (un usuario migrado desde un origen Duende cuyo indicador `ChangePassword` estaba activado; consulte [Migración](migration)). Una vez superadas la contraseña y cualquier paso de MFA que el usuario tenga o deba registrar, la respuesta es:

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` se genera igual que el token del correo de contraseña olvidada: se canjea en `POST /api/auth/reset-password` como `token`. La interfaz de inicio de sesión predeterminada envía al usuario a `/reset-password?p={resetToken}&reason=password_change_required`, donde la página de restablecimiento explica por qué está allí. Un restablecimiento correcto establece la nueva contraseña y borra el requisito; el siguiente inicio de sesión es uno normal. La misma respuesta la dan `POST /api/auth/mfa/verify` (véase más abajo) y las confirmaciones de configuración inicial de TOTP y WebAuthn cuando terminan un inicio de sesión con contraseña. Los inicios de sesión con SAML, OIDC y passkey no se controlan.

### Registro {#register}

```
POST /api/auth/register
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Crea una nueva cuenta de usuario y envía un correo de verificación. Devuelve `201 { "success": true, "userId": "..." }`. Campos opcionales: `locale` (etiqueta BCP-47 que se persiste en el usuario) y `customAttributes` (un mapa de cadenas).

El registro es deliberadamente **neutral frente a la enumeración**: si el correo electrónico ya está registrado, la respuesta es el mismo `201` neutral (con un `userId` desechable) y, en su lugar, se envía a la persona titular real un aviso de inicio de sesión o restablecimiento. El registro también tiene un límite de frecuencia por IP: `429 rate_limited` cuando se supera (la ventana y el límite se configuran mediante `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes`).

Una dirección de correo sujeta a la [regla de inicio de sesión](organizations#sign-in-rules) de una organización o a los `registrationDomains` de una conexión se responde antes de crear nada: `409 sso_required` con una `redirectUrl` que lleva la dirección como `loginHint` cuando la regla excluye la contraseña y permite exactamente un método externo, o cuando ninguna regla alcanza la dirección y una conexión es dueña de su dominio, y el `403` de [Rechazos por reglas de inicio de sesión](#sign-in-rule-refusals) cuando la regla excluye la contraseña y permite ninguno o varios. Depende solo del dominio de la dirección, así que no revela nada sobre si la cuenta existe.

### Confirmar correo electrónico {#confirm-email}

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

Confirma la dirección de correo electrónico del usuario con el token del correo de verificación. `GET` es el enlace en el que se hace clic en el correo: muestra una página de un solo clic y no cambia nada. El botón de la página envía el token con `POST`, y el navegador es redirigido a `/login?email_confirmed=1`. Un programa que llama a `POST` recibe JSON (el token también puede enviarse en un cuerpo JSON como `{ "token": "..." }`); la respuesta incluye un `appLink` opcional (destino de "continuar a la aplicación"). Una confirmación que completa la [reclamación de una cuenta sin contraseña](user-upgrade) lleva en su lugar a elegir una contraseña: el navegador es redirigido a `/login/reset-password?p={token}`, y la respuesta JSON lleva la dirección completa de esa página en `setPasswordUrl` (`null` en otro caso). En una cuenta ya confirmada, pulsar el botón no agota el enlace, salvo que esa pulsación complete la toma de posesión de una cuenta sin contraseña: hasta que el enlace caduque, cambie la dirección de la cuenta u otra cosa cambie el sello de seguridad de la cuenta (un restablecimiento de contraseña, por ejemplo), pulsarlo de nuevo acepta la invitación que esté abierta en ese momento.

Cuando el registro provino de un inicio de sesión, todas las direcciones `/login` a las que se lleva al navegador lo conservan: `continue_client` nombra el cliente y `returnUrl` contiene la solicitud a la que volver, cada uno cuando el registro lo tenía. Un `returnUrl` de más de 2048 caracteres se omite. Eso abarca la redirección de éxito, las redirecciones con `error=` y el enlace de inicio de sesión de las respuestas de enlace caducado y de correo ya confirmado de la página de un solo clic.

### Proveedores {#providers}

```
GET /api/auth/providers
```

Devuelve la lista de proveedores de identidad externos configurados (para mostrar los botones de SSO):

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

Las conexiones con `AllowedDomains` configurado se **excluyen**: a esas se llega primero por el correo electrónico mediante `/api/auth/sso-check`, en lugar de mediante un botón. `turnstileSiteKey` se establece cuando Cloudflare Turnstile está configurado (la interfaz de inicio de sesión debe entonces enviar un `turnstileToken` con las solicitudes de inicio de sesión, registro y contraseña).

### Cierre de sesión {#logout}

```
POST /api/auth/logout
```

Termina la sesión de quien llama de la misma forma que `/connect/endsession`: se envían tokens de cierre de sesión por back-channel (canal de retorno) a las partes de confianza que tienen un URI registrado, se revocan las concesiones emitidas para esa sesión y se borra la cookie de autenticación. Requiere autenticación por cookie y una solicitud del mismo origen. Devuelve `200`:

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` enumera las URL de cierre de sesión por front-channel que quien llama debe cargar (iframes ocultos) para terminar el cierre de sesión en el navegador; está vacío cuando ningún cliente ha registrado una. Consulte [Cierre de sesión por front-channel](front-channel-logout).

Con sesiones del lado del servidor, si la sesión no se puede leer (un fallo de almacenamiento o del cifrado en reposo), no se cierra nada: la respuesta es `503 temporarily_unavailable` con `Retry-After: 30`, y la cookie se conserva. `/connect/endsession` y los endpoints de cierre de sesión de SAML responden del mismo modo.

### Contraseña olvidada {#forgot-password}

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

Devuelve `200` exista o no la cuenta (contra la enumeración), salvo que la solicitud se rechace: demasiadas solicitudes desde una misma dirección (`429`), una comprobación antibot fallida donde haya una configurada (`400`) o la regla de inicio de sesión de más abajo (`403`). Ninguno de estos casos depende de la cuenta. Si el usuario existe y tiene contraseña, o un directorio [cambió la dirección de la cuenta](scim#a-change-of-address) y nadie la ha demostrado, o se confirmó la [reclamación de una cuenta sin contraseña](user-upgrade) y no se eligió ninguna contraseña, envía un correo de restablecimiento. A una cuenta así no se le envía nada cuando un restablecimiento de contraseña [no es una vía de entrada](scim#how-the-person-gets-back-in).

El parámetro de consulta opcional `returnUrl` (`POST /api/auth/forgot-password?returnUrl=...`) es el inicio de sesión que la persona está dejando. La interfaz de inicio de sesión predeterminada lo envía. El enlace de restablecimiento lo arrastra:

| El `returnUrl` enviado | El enlace de restablecimiento añade |
|---|---|
| Una ruta de este servidor, o una URL absoluta del origen del emisor, de 2048 caracteres como máximo, sin `request_uri` (una solicitud enviada con PAR caduca en minutos) | `&returnUrl=...` |
| Cualquier otro que nombre un `client_id` | `&continue_client=...` |
| Cualquier otra cosa, o nada | Nada |

Si la [regla de inicio de sesión](organizations#sign-in-rules) de la organización de la dirección excluye la contraseña, la solicitud se rechaza con el `403` de [Rechazos por reglas de inicio de sesión](#sign-in-rule-refusals) y no se envía ningún correo. El rechazo depende del dominio, así que sigue sin revelar nada sobre si la cuenta existe.

### Restablecer contraseña {#reset-password}

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | Descripción |
|---|---|
| `weak_password` | No cumple los requisitos de seguridad |
| `invalid_token` | El token está mal formado. O el token ya no es válido. Eso incluye una cuenta desactivada y una cuenta cuya contraseña, dirección o segundos factores otra persona cambió mientras se hacía el restablecimiento: su cambio se mantiene y hace falta un enlace nuevo. Un enlace abierto para una cuenta que ya está desactivada no se consume: funciona si la cuenta vuelve a activarse mientras el enlace sigue siendo válido. |
| `token_expired` | El token ha caducado (validez predeterminada de 60 minutos, configurable mediante `Auth:PasswordResetExpiryMinutes`) |
| `concurrent_update` | La cuenta no dejó de cambiar mientras se escribía la contraseña (`409`). No se cambió nada y el enlace todavía se puede usar. |
| `sign_in_method_not_allowed` | La organización del usuario almacenado no permite la contraseña (`403`, con `allowedMethods`). Se comprueba al canjear el token, así que también cubre un enlace enviado antes de la regla, y el token no se gasta. |
| `address_changed_contact_admin` | El dominio de la dirección está [encaminado a una conexión](scim#how-the-person-gets-back-in), y la cuenta, cuya [dirección cambió un directorio](scim#a-change-of-address) y nadie ha demostrado, todavía tiene un inicio de sesión de empresa, una passkey o un segundo factor (`403`). No se elimina nada y el token no se gasta. Solo se rechaza una cuenta que todavía tenga uno de estos tres. Por eso, el enlace de una invitación que se envió de nuevo antes de que el dominio se encaminara sigue funcionando, porque al enviar de nuevo la invitación ya se habían eliminado todos. |

En una cuenta cuya [dirección cambió un directorio](scim#a-change-of-address) y nadie ha demostrado, solo funciona un enlace enviado a la nueva dirección; cualquier otro token es `invalid_token`. Canjearlo elimina primero la contraseña anterior, los segundos factores, las passkeys, los inicios de sesión de empresa y las sesiones, y después establece la contraseña y confirma la dirección.

Un restablecimiento correcto también borra la marca `password_change_required` del usuario.

Un enlace enviado por correo, para restablecer la contraseña o como invitación, solo se canjea mientras la cuenta conserve la dirección a la que se envió: en cuanto la dirección cambia, la respuesta es `400 invalid_token`. Los enlaces enviados por una versión anterior no indican adónde fueron y funcionan como antes.

### Sesión {#session}

```
GET /api/auth/session
```

Devuelve la información de la sesión actual si hay autenticación:

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

Devuelve `401` si no hay autenticación.

### Aplicaciones {#apps}

```
GET /api/auth/apps
```

Devuelve los enlaces a las aplicaciones del inquilino para el lanzador "volver a la aplicación" de la página de cuenta: los clientes habilitados que tienen un URI de inicio (se prefiere `initiateLoginUri` a `clientUri`). Cada entrada es `{ clientId, clientName, homeUri, logoUri, isDefault }`; exactamente una aplicación se marca como predeterminada (el cliente marcado, o el único cliente con un URI de inicio). Requiere autenticación por cookie.

### Perfil (autoservicio) {#profile-self-service}

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

El usuario autenticado lee y actualiza sus propios campos de perfil no sensibles: `firstName`, `lastName`, `companyName`, `phone`, `locale`. Los campos null no se modifican; el correo electrónico, la contraseña, los roles, el estado de activación y la organización **no** se pueden editar aquí. Ambos devuelven el perfil `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`. `GET` también devuelve `accountExport` y `accountErasure`, que indican si la página de cuenta ofrece la exportación de datos y la eliminación de la cuenta (véase [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)). Un `PATCH` que coincide con otro cambio de la cuenta se vuelve a aplicar sobre él; si la cuenta no deja de cambiar, la respuesta es `409 concurrent_update` y no se escribe nada. Un campo enviado con el valor que tenía la cuenta cuando la solicitud la leyó queda como lo dejó ese otro cambio.

### Sesiones (autoservicio) {#sessions-self-service}

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

Enumera y termina las propias sesiones de SSO del usuario autenticado. Necesitan sesiones del lado del servidor, que son opcionales: llame a `AddAuthagonalServerSideSessions(configuration)` después de `AddAuthagonal` (Azure Table Storage, leyendo `Storage:ConnectionString` o `Storage:TableServiceUri`), o registre sus propios `ITicketStore` e `IUserSessionRegistry`. Sin un registro de sesiones, `GET` devuelve una lista vacía, `revoke-others` devuelve `{ "revoked": 0 }` y `DELETE` devuelve `404 not_supported`. Las rutas `DELETE` y `POST` requieren una solicitud del mismo origen. Cuando inicia sesión un navegador cuya cookie nombra una sesión que no se puede leer ni decodificar, esa sesión se elimina, de modo que una copia de la cookie antigua ya no abre nada. El inicio de sesión no lee la sesión antigua y espera como máximo 2 segundos a que se elimine. Tiene éxito incluso si la eliminación falla o tarda más: se registra una advertencia y la cookie antigua abre la sesión antigua en cuanto pueda leerse, hasta que caduque. Si la sesión antigua era de otro usuario, su entrada permanece en la lista de ese usuario hasta que caduque o se revoque. Al eliminar la sesión antigua, su entrada desaparece de la lista, pero sus concesiones permanecen: duran hasta que caducan, y `POST /revoke-others` o retirar el consentimiento de la aplicación las termina. Un inicio de sesión sobre una sesión que sí se puede leer también la elimina, y si la eliminación falla, falla el inicio de sesión. Si a los 2 segundos sigue en curso, se deja terminar y el inicio de sesión continúa: hasta que termine, la cookie antigua sigue abriendo la sesión antigua y, si falla, lo hace hasta que la sesión caduque o se revoque.

`GET` devuelve las sesiones, con la actividad más reciente primero:

```json
{
  "sessions": [
    {
      "sessionId": "...",
      "current": true,
      "createdAt": "2026-10-01T02:11:40+00:00",
      "lastSeenAt": "2026-10-04T05:30:12+00:00",
      "expiresAt": "2026-10-08T02:11:40+00:00",
      "ip": "203.0.113.7",
      "userAgent": "Mozilla/5.0 ..."
    }
  ]
}
```

`DELETE` termina una sesión y devuelve `{ "revoked": 1 }`, o `404 session_not_found`. `POST /revoke-others` termina todas las sesiones excepto la de quien llama y devuelve `{ "revoked": <count> }`. Ambos notifican además a las partes de confianza de cada sesión terminada (cierre de sesión por back-channel y por front-channel) y revocan las concesiones vinculadas a ella, de modo que los tokens de actualización guardados en ese dispositivo dejan de funcionar. La página de cuenta de la interfaz de inicio de sesión muestra esta lista cuando hay un registro de sesiones registrado.

`POST /revoke-others` termina también los dispositivos aprobados desde este navegador mediante el [flujo de dispositivo](#device-authorization-rfc-8628). Un dispositivo así lleva el `sid` de este navegador, y sus concesiones de actualización registran, a través de las rotaciones, que proceden del flujo de dispositivo; se revocan, junto con los tokens de acceso emitidos con ellas. Una concesión de actualización de la sesión actual que no registra cómo se emitió, escrita por una versión anterior, también se termina, porque puede ser de un dispositivo: una parte de confianza que inició sesión desde este navegador antes de la actualización vuelve a iniciar sesión. No se envía ningún cierre de sesión por back-channel para la sesión actual, y un dispositivo aprobado que todavía no ha recibido sus tokens los sigue recibiendo.

Los permisos (grants) se identifican por el `sid` que llevan. Los permisos de una sesión cuyo `sid` no puede conocerse (una entrada escrita por una versión anterior cuyo ticket este nodo no puede leer, o un inicio de sesión sin claim `sid`) se conservan. Un registro propio cuyo `SessionId` no sea ese `sid` establece `SessionDescriptor.GrantSessionId`. La biblioteca no tiene ninguna ruta de administración que termine una sola sesión: un host que la termine mediante `IUserSessionRegistry.RevokeAsync` elimina sus permisos con `GrantRevocation.RevokeSessionGrantsAsync` y ese valor.

### Comprobación de SSO {#sso-check}

```
GET /api/auth/sso-check?email=user@acme.com
```

Comprueba si el dominio del correo electrónico exige SSO:

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

Si no se exige SSO:

```json
{
  "ssoRequired": false
}
```

### Métodos de inicio de sesión {#sign-in-methods}

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

Anónima como la comprobación de SSO y leída solo a partir del dominio del correo, así que nunca dice si existe una cuenta. Responde qué métodos permite a esa dirección la [regla de inicio de sesión](organizations#sign-in-rules) de una organización, para que la aplicación de inicio de sesión muestre solo esos, con un aviso de que la organización limita cómo inician sesión sus miembros:

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` es `password`, `passkey`, `oidc` o `saml`; `id` es `password`, `passkey` o el id de la conexión, y `name` el nombre visible de la conexión. No se devuelve nada más de la regla: ni ids de inquilino, ni pins, ni la organización. Una dirección sin regla, una mal formada y una ausente responden `{ "restricted": false, "methods": [] }`, y la aplicación de inicio de sesión muestra todos los métodos como antes. La consulta es una pista para una interfaz de inicio de sesión. La aplicación de la regla no depende de ella, porque cada vía de entrada consulta la regla por sí misma.

### Rechazos por reglas de inicio de sesión {#sign-in-rule-refusals}

Cuando la [regla de inicio de sesión](organizations#sign-in-rules) de una organización rechaza un inicio de sesión, el inicio de sesión con contraseña, la finalización del inicio sin contraseña, el registro, el olvido de contraseña y el restablecimiento de contraseña responden `403`:

```json
{
  "error": "sign_in_method_not_allowed",
  "error_description": "Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
  "allowedMethods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" },
    { "id": "password", "type": "password", "name": "Email and password" }
  ]
}
```

| `error` | Significado |
|---|---|
| `sign_in_method_not_allowed` | El método no está entre los que la regla permite. `error_description` nombra los permitidos. |
| `sign_in_account_not_managed` | La conexión está permitida, pero su token no procede del inquilino de Entra fijado (`tid`) ni del dominio alojado (`hd`) de la organización, o no lleva esa declaración. `error_description` nombra la cuenta que debe usarse. |

`allowedMethods` enumera lo que permite la regla, con la forma de la consulta anterior: primero las conexiones, luego la passkey, luego la contraseña. `error_description` está en inglés; una interfaz de inicio de sesión debería mostrar su propia traducción de `error`.

La devolución de llamada OIDC y el ACS de SAML rechazan con una redirección, antes de crear ningún usuario, a la dirección de retorno del propio inicio de sesión. En el flujo normal es `/connect/authorize`, que envía a la aplicación de inicio de sesión `?error=<code>` sin la descripción, así que una interfaz de inicio de sesión propia debe mostrar su propia frase para el código. Un inicio de sesión comenzado con `idp_hint`, o dirigido a la conexión de una organización antes de que nadie iniciara sesión, devuelve en cambio el error a la aplicación, en su `redirect_uri`.

Un inicio de sesión de empresa que una cuenta ya tiene, y que no demuestra su [dirección cambiada](scim#a-change-of-address), vuelve del mismo modo, con `error=address_changed`: a la aplicación de inicio de sesión como `?error=address_changed`, o a la aplicación en su `redirect_uri`, con un `error_description`. Cuando un restablecimiento de contraseña [no es una vía de entrada](scim#how-the-person-gets-back-in), el código es `address_changed_contact_admin` en ambos sitios.

Una sesión existente se vuelve a comprobar con la regla. En `/connect/authorize`, una sesión cuyo método ya no se permite se cierra y se envía a iniciar sesión (`login_required` con `prompt=none`), y un refresh se rechaza con `invalid_grant` conservando la concesión, así que la sesión vuelve cuando la regla vuelve a permitir el método de la sesión. Un token emitido por `POST /api/v1/token` queda exento. Véase [Una sesión se vuelve a comprobar](organizations#a-session-is-checked-again).

### Política de contraseñas {#password-policy}

```
GET /api/auth/password-policy
```

Devuelve los requisitos de contraseña del servidor (configurados mediante `PasswordPolicy` en la configuración):

```json
{
  "rules": [
    { "rule": "minLength", "value": 8, "label": "At least 8 characters" },
    { "rule": "uppercase", "value": null, "label": "Uppercase letter" },
    { "rule": "lowercase", "value": null, "label": "Lowercase letter" },
    { "rule": "digit", "value": null, "label": "Number" },
    { "rule": "specialChar", "value": null, "label": "Special character" }
  ]
}
```

La interfaz de inicio de sesión predeterminada consulta este endpoint en la página de restablecimiento de contraseña para mostrar los requisitos de forma dinámica.

## Requisitos de contraseña predeterminados {#default-password-requirements}

Con la configuración predeterminada, las contraseñas deben cumplir todos estos requisitos:

- Al menos 8 caracteres
- Al menos una letra mayúscula
- Al menos una letra minúscula
- Al menos un dígito
- Al menos un carácter no alfanumérico
- Al menos 2 caracteres distintos

Se pueden personalizar mediante la sección de configuración `PasswordPolicy`; consulte [Configuración](configuration).

## Endpoints de MFA {#mfa-endpoints}

### Verificación de MFA {#mfa-verify}

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

Verifica una comprobación de MFA. Si tiene éxito, establece la cookie de autenticación y devuelve la información del usuario. Si la comprobación procede de un inicio de sesión con contraseña de un usuario marcado para cambiar su contraseña, un código correcto se responde con `403 password_change_required` y un `resetToken` en su lugar (la comprobación se consume y no se establece ninguna cookie; véase [Inicio de sesión](#login)). Una cuenta desactivada después del primer paso del inicio de sesión recibe `403 account_disabled`, antes de comprobar o gastar ningún código.

**Métodos:**

| `method` | Campos obligatorios | Descripción |
|---|---|---|
| `totp` | `code` (6 dígitos) | Contraseña de un solo uso basada en el tiempo, de una aplicación de autenticación |
| `webauthn` | `assertion` (cadena JSON) | Respuesta de aserción de WebAuthn de `navigator.credentials.get()` |
| `recovery` | `code` (`XXXX-XXXX`) | Código de recuperación de un solo uso (se consume al usarlo) |

**Semántica de los reintentos:** un código incorrecto **no** consume la comprobación: el código se valida primero y la comprobación solo se consume si tiene éxito, de modo que el usuario puede reintentar con el mismo `challengeId` tras teclear mal un dígito (`401 invalid_code` / `assertion_failed`). Cada comprobación tolera **5 intentos fallidos**; el quinto fallo la consume y devuelve `401 too_many_attempts`, lo que obliga a iniciar sesión de nuevo (esto limita la fuerza bruta contra TOTP a 5 intentos por comprobación). Las comprobaciones también caducan (5 minutos por defecto, `Auth:MfaChallengeExpiryMinutes`); un `challengeId` caducado, desconocido o ya consumido devuelve `invalid_challenge`. Los códigos TOTP tienen además protección contra la reutilización: se rechaza un código de un intervalo de tiempo ya usado.

Los factores erróneos cuentan para el mismo bloqueo de cuenta que las contraseñas erróneas (`Auth:MaxFailedAttempts`), y una cuenta bloqueada se rechaza aquí con `423 locked_out`. En una cuenta con segundo factor, el paso de la contraseña deja el contador como está; se borra cuando se completa el inicio de sesión.

### Cambiar los factores {#changing-factors}

Con un segundo factor activo en la cuenta, `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` y `DELETE credentials/{credentialId}` necesitan una sesión que haya completado la autenticación multifactor y, en caso contrario, devuelven `403`:

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

El primer factor se puede inscribir desde una sesión iniciada solo con contraseña. El sello de seguridad se rota antes de que el factor quede activo, por lo que las demás sesiones terminan, y la actual se vuelve a emitir. Estos endpoints responden `401` a una sesión emitida con un sello anterior. Un token de configuración inicial emitido con un sello anterior recibe `401` mientras la cuenta no tenga ningún segundo factor activo, y `403` `mfa_required` una vez que tenga uno. `/api/auth/mfa/verify` responde `invalid_challenge` a una comprobación emitida con un sello anterior. Un enlace de verificación de correo enviado antes de la inscripción también deja de funcionar. Un usuario con contraseña confirma la dirección mediante un restablecimiento de contraseña; para una cuenta sin ella, un administrador envía un nuevo correo de verificación (`POST /api/v1/profile/{userId}/send-verification-email`, véase la [API de administración](admin-api#send-verification-email)).

### Estado de MFA {#mfa-status}

```
GET /api/auth/mfa/status
```

Devuelve los métodos de MFA inscritos del usuario. Requiere autenticación por cookie o la cabecera `X-MFA-Setup-Token`.

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

`offered` es `false` cuando el `MfaPolicy` de todos los clientes es `Disabled`, es decir, el inquilino tiene la MFA desactivada, de modo que la interfaz de configuración puede ocultarse. Las entradas de códigos de recuperación llevan además `isConsumed`.

### Configuración inicial de TOTP {#totp-setup}

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

Cuando la confirmación es el último paso de un inicio de sesión con contraseña de un usuario marcado para cambiar su contraseña (se hizo con un token de configuración inicial), el registro se mantiene, el token de configuración inicial se consume y la respuesta es `403 password_change_required` con un `resetToken` (véase [Inicio de sesión](#login)). La confirmación de WebAuthn que sigue hace lo mismo.

Con un token de configuración inicial, confirmar completa un inicio de sesión, por lo que una cuenta bloqueada se rechaza con `423 locked_out`, igual que la rechaza `/api/auth/mfa/verify`. Esto vale también para la confirmación de WebAuthn que sigue.

Confirmar un primer factor activa además la autenticación multifactor en la cuenta. Cuando eso no se puede escribir porque la cuenta no deja de cambiar, el factor se vuelve a quitar y la respuesta es `409 concurrent_update`: no se ha inscrito nada. Empiece de nuevo la configuración desde la misma sesión, o con el mismo token de configuración inicial, que caduca cuando habría caducado; si entretanto otra persona ha cerrado las sesiones de la cuenta, inicie sesión otra vez. Esto vale también para la confirmación de WebAuthn de más abajo.

### Configuración inicial de WebAuthn / passkey {#webauthn--passkey-setup}

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

La inscripción de una passkey requiere **primero una credencial TOTP confirmada** (`400 totp_required_first`): las passkeys son una comodidad por dispositivo que se superpone a un factor base portátil, de modo que una cuenta nunca puede quedarse solo con passkeys y atada a un dispositivo. Los usuarios cuyo dominio de correo electrónico se enruta a SSO no pueden inscribir una passkey local (`400 sso_managed`), porque eludiría el IdP del inquilino. Un ID de credencial ya registrado en **cualquier** cuenta, incluida la del propio usuario que se inscribe, se rechaza con `409 credential_already_registered`, porque un duplicado reiniciaría el contador de firmas de esa credencial y haría que dos filas compartieran una misma entrada de búsqueda.

### Códigos de recuperación {#recovery-codes}

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

Genera 10 códigos de recuperación de un solo uso. Requiere que haya al menos un método principal (TOTP o WebAuthn) inscrito. Regenerarlos sustituye todos los códigos de recuperación existentes.

### Eliminar una credencial de MFA {#remove-mfa-credential}

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

Elimina una credencial de MFA concreta. Si se elimina el último método principal, la MFA se desactiva para el usuario. Requiere una sesión de cookie real: un token de configuración inicial se rechaza con `403 session_required` (los tokens de configuración solo existen para añadir un primer factor, nunca para rebajar la MFA).

### Inicio de sesión sin contraseña con passkey {#passwordless-passkey-login}

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

Inicio de sesión con credencial detectable (passkey residente) sin contexto previo del usuario: `begin` emite un desafío de aserción con una lista `allowCredentials` vacía, y `complete` resuelve el usuario **a partir de** la passkey elegida, verifica la aserción y le inicia sesión (la sesión lleva el marcador de MFA, ya que una passkey es una autenticación fuerte resistente al phishing). Como no se identificó a ningún usuario antes de la ceremonia, el paso 6 de WebAuthn §7.2 hace aquí obligatorio el identificador de usuario del autenticador: una aserción sin él se rechaza con `401 user_handle_required`, y una que nombre una cuenta distinta de la propietaria de la credencial, con `401 credential_not_found`. Si el dominio de correo electrónico del usuario resuelto se enruta a SSO, el inicio de sesión se rechaza con `409 sso_required` + `redirectUrl`, para que una passkey local no pueda esquivar un IdP obligatorio.

Si la [regla de inicio de sesión](organizations#sign-in-rules) de la organización del usuario excluye la passkey, `complete` se rechaza con el `403` de [Rechazos por reglas de inicio de sesión](#sign-in-rule-refusals), tras la comprobación `sso_required`. Un inicio de sesión con passkey cuenta como `passkey`.

Mientras un [cambio de dirección](scim#a-change-of-address) hecho por un directorio está sin demostrar, a una passkey que supera estas comprobaciones se responde `403 address_changed`, o `403 address_changed_contact_admin` cuando una [regla de inicio de sesión](organizations#sign-in-rules) excluye la contraseña.

## Autorización de dispositivos (RFC 8628) {#device-authorization-rfc-8628}

### Solicitar un código de dispositivo {#request-device-code}

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

Devuelve un código de dispositivo, un código de usuario y un URI de verificación:

```json
{
  "device_code": "abc123...",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://auth.example.com/device",
  "verification_uri_complete": "https://auth.example.com/device?user_code=ABCD-EFGH",
  "expires_in": 300,
  "interval": 5
}
```

Cuando el cliente nombra un [conjunto de marca](branding#branding-sets), `verification_uri_complete` termina además en `&client_id=...`, para que las páginas de inicio de sesión puedan vestir ese conjunto. `GET /device` pasa `user_code` y `client_id` a la página `/device` de la aplicación de inicio de sesión. `verification_uri` nunca lleva un cliente.

`expires_in` procede del `DeviceCodeLifetimeSeconds` del cliente (300 por defecto). El dispositivo muestra al usuario el `verification_uri` y el `user_code`, y después consulta periódicamente el endpoint de tokens con el `device_code`, con una separación no inferior a `interval` segundos, o el endpoint de tokens responde `slow_down` (RFC 8628 §3.5). Mientras el usuario no lo haya aprobado, el endpoint de tokens devuelve `authorization_pending`. El usuario visita el URI de verificación, inicia sesión e introduce el código de usuario para aprobarlo.

### Mostrar la solicitud antes de aprobarla {#show-the-request-before-approving}

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

Requiere autenticación por cookie. Describe lo que concedería el código, para que la pantalla de aprobación pueda mostrar al usuario qué aplicación lo solicita antes de que la apruebe (un flujo de dispositivo iniciado por un atacante y aprobado en una solicitud opaca es el patrón de consentimiento ilícito del que advierte RFC 8628 §5.4):

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` es lo que se concedería realmente, tras el control de roles por usuario sobre los ámbitos restringidos por rol, no la solicitud sin procesar. Errores: `401 not_authenticated`, `400 user_code_required`, `400 invalid_user_code` (desconocido, consumido o caducado), `400 expired`. Comparte el contador de límite de frecuencia de la aprobación (más abajo).

### Aprobar el dispositivo {#approve-device}

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

Requiere autenticación por cookie y una solicitud del mismo origen. `scopes` es opcional (separado por espacios): solo puede reducir aquello a lo que el usuario tiene derecho, nunca ampliarlo, y omitirlo concede todo aquello a lo que tiene derecho. Aprueba el código de dispositivo para el usuario actual y devuelve `200 { "approved": true }`. El dispositivo puede entonces canjear el código de dispositivo por tokens en el endpoint de tokens con el tipo de concesión `urn:ietf:params:oauth:grant-type:device_code`.

El código enviado se normaliza según RFC 8628 §6.1 antes de buscarlo: se pasa a mayúsculas y se descarta todo carácter que no pertenezca al alfabeto de 31 caracteres de los códigos. `ABCD-EFGH`, `abcd-efgh`, `ABCDEFGH`, `ABCD EFGH` y un copiar y pegar que convirtió el guion en una raya son todos el mismo código. El guion solo existe para que el código sea más fácil de leer en voz alta.

| Estado | `error` | Significado |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | Igual que para `info` |
| 401 | `not_authenticated` | El sello de seguridad de la cuenta ha cambiado desde que se inició esta sesión, o el usuario está desactivado o eliminado. Se cierra la sesión |
| 400 | `invalid_scope` | Se indicó `scopes`, pero ninguno de ellos es un ámbito al que el usuario tenga derecho |
| 403 | `access_denied` | El usuario no tiene derecho a ninguno de los ámbitos solicitados (`Scope.AllowedRoles`) |
| 403 | `mfa_enrolment_required` | La política de MFA efectiva del cliente es `Required` y el usuario no tiene segundo factor; inscríbase y vuelva a aprobar |

La introducción del código tiene un límite de diez intentos por minuto y por sujeto (RFC 8628 §5.1), compartido entre `info`, `approve` y `deny`; el undécimo devuelve `429`. Ese contador es por nodo con el limitador de frecuencia en proceso predeterminado, por lo que un despliegue con varias réplicas también debería aplicar el límite en el perímetro.

### Denegar el dispositivo {#deny-device}

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

Requiere autenticación por cookie y una solicitud del mismo origen. Registra la negativa del usuario y devuelve `200 { "success": true }`. La siguiente consulta del dispositivo al endpoint de tokens recibe `access_denied` (RFC 8628 §3.5) en lugar de `authorization_pending` hasta que el código caduca. Los mismos errores y el mismo contador de límite de frecuencia que `info`.

## Introspección de tokens (RFC 7662) {#token-introspection-rfc-7662}

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

O con credenciales codificadas como formulario:

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

Devuelve los metadatos del token:

```json
{
  "active": true,
  "sub": "user-id",
  "client_id": "my-app",
  "scope": "openid profile",
  "iss": "https://auth.example.com",
  "exp": 1234567890,
  "iat": 1234567890,
  "token_type": "Bearer"
}
```

Los tokens inactivos o no válidos devuelven `{ "active": false }`. Admite tanto tokens de acceso JWT como tokens de actualización opacos.

Cuando un directorio ha dado a la cuenta del token otra dirección de correo, la respuesta es `{ "active": false }` hasta que se demuestre la nueva dirección, y lo sigue siendo después para un token anterior a la demostración (véase [Un cambio de dirección](scim#a-change-of-address)).

Un servidor que no ha leído ninguna clave de firma no puede juzgar un JWT y responde `503` `temporarily_unavailable` con `Retry-After: 30`, no `{ "active": false }`; un token de actualización, que no necesita clave, se sigue inspeccionando.

Un almacén que no se puede leer mientras se juzga el token hace que la solicitud falle con `500` `server_error`, de modo que `{ "active": false }` nunca es la respuesta para un token que nadie pudo comprobar. Vuelva a preguntar.

## Endpoints de consentimiento {#consent-endpoints}

### Información del consentimiento {#consent-info}

```
GET /consent/info?client_id=my-app
```

Requiere autenticación por cookie. Devuelve los detalles del cliente y los ámbitos solicitados para la página de consentimiento. Los ámbitos no se toman de la cadena de consulta: son la oferta que el endpoint de autorización registró para este usuario y este cliente (tras el filtrado por derechos de rol), de modo que un enlace manipulado no puede poner el nombre de un cliente de confianza encima de una lista de permisos elegida por quien llama.

```json
{
  "clientId": "my-app",
  "clientName": "My Application",
  "description": null,
  "clientUri": null,
  "logoUri": null,
  "scopes": ["openid", "profile", "email"],
  "scopeDetails": [
    { "name": "openid", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "profile", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "email", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null }
  ]
}
```

`scopeDetails` va en paralelo a `scopes` (mismo orden, una entrada por ámbito), de modo que una aplicación de inicio de sesión que solo lee `scopes` sigue funcionando. Cada entrada lleva la presentación registrada para ese ámbito:

| Campo | Significado |
|---|---|
| `name` | El nombre del ámbito, como en `scopes`. |
| `displayName` | El nombre para mostrar registrado, o `null` cuando el ámbito no está registrado. |
| `description` | La descripción registrada, o `null`. |
| `emphasize` | `true` cuando el ámbito está registrado como relevante, de modo que la pantalla puede destacarlo. El valor predeterminado es `false`. |
| `required` | `true` cuando el ámbito está registrado como no rechazable: la pantalla lo muestra marcado y bloqueado. El valor predeterminado es `false`. |
| `group` | El encabezado bajo el que agrupar el ámbito, o `null` para mostrarlo por separado. |

Un ámbito que no está registrado produce `null` en `displayName`, `description` y `group` y `false` en los dos indicadores, y la aplicación de inicio de sesión recurre a sus propios textos. Consulte [Ámbitos](scopes) para registrar los textos.

Errores:

| Estado | Cuerpo | Cuándo |
|---|---|---|
| `401` | ninguno | No hay ningún usuario con la sesión iniciada. |
| `404` | `{ "error": "client_not_found" }` | `client_id` desconocido. |
| `400` | `{ "error": "no_pending_consent_request" }` | No hay ninguna oferta de consentimiento vigente para este usuario y este cliente (no se registró ninguna, o caducó). |

### Enviar el consentimiento {#submit-consent}

```
POST /consent
Content-Type: application/json

{
  "clientId": "my-app",
  "decision": "allow",
  "scopes": ["openid", "profile", "email"],
  "returnUrl": "/connect/authorize?..."
}
```

Registra la decisión de consentimiento del usuario (requiere autenticación por cookie) y devuelve `{ "redirect": "..." }` para que la SPA navegue a ella. Si se permite, los ámbitos concedidos se persisten (filtrados por el `AllowedScopes` del cliente, de modo que un cuerpo manipulado no puede registrar ámbitos que el cliente no podría solicitar) y la redirección apunta de vuelta al flujo de autorización. Con `"decision": "deny"`, la redirección apunta al `redirect_uri` del cliente con un error `access_denied`. Una solicitud enviada por push (`request_uri`) se responde igual, en la `redirect_uri` y con el `state` que se enviaron. La página puede seguir esta respuesta tal cual: el servidor solo pone en ella una `redirect_uri` que el cliente haya registrado, o `/`. Una página de consentimiento propia no debe limitarla a las URL de inicio de las aplicaciones, como hace `resolveRedirect`, porque un cliente así no necesita tener URL de inicio y puede estar en loopback o en un esquema personalizado; rechace únicamente los esquemas que ejecutan script (`javascript:`, `data:`, `vbscript:`, `blob:`).

Una sesión cuya cuenta ha cambiado de sello de seguridad, o cuyo usuario está desactivado o eliminado, no registra nada: se cierra y recibe `401`.

### Listar concesiones {#list-grants}

```
GET /consent/grants
```

Devuelve todas las aplicaciones que el usuario ha autorizado:

```json
[
  {
    "clientId": "my-app",
    "clientName": "My Application",
    "scopes": ["openid", "profile", "email"],
    "consentedAt": "2026-04-09T12:00:00Z"
  }
]
```

### Revocar una concesión {#revoke-grant}

```
DELETE /consent/grants/{clientId}
```

Revoca el consentimiento de una aplicación concreta. Se pedirá al usuario que vuelva a dar su consentimiento en su próximo inicio de sesión.

## Descubrimiento y claves de firma (JWKS) {#discovery-and-signing-keys-jwks}

Ambos son públicos y anónimos. Son lo que usa un servidor de recursos para validar los tokens que emite este servidor.

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- Las dos rutas de metadatos devuelven el mismo documento de descubrimiento; su `jwks_uri` es `{issuer}/.well-known/openid-configuration/jwks`.
- El JWKS enumera todas las claves de firma no caducadas (`kty`, `use`, `kid`, `alg`, y `crv`/`x`/`y` para las claves EC). La rotación publica la siguiente clave con días de antelación, de modo que a una copia en caché nunca le falta la clave con la que se firmó un token.
- Las respuestas llevan `Cache-Control: public, max-age=3600`.
- La firma es solo ES256; el descubrimiento anuncia `id_token_signing_alg_values_supported: ["ES256"]`.
- El emisor procede de `ITenantContext` y las claves de `IKeyManager`, de modo que un host multiinquilino con un gestor de claves por inquilino sirve claves por inquilino.
- Un nodo que no ha leído ninguna clave de firma responde a la petición del JWKS con `503` `temporarily_unavailable` y `Retry-After: 30`, no con un conjunto de claves vacío.

## Comportamiento del endpoint de autorización {#authorization-endpoint-behaviour}

`GET /connect/authorize` es el punto de entrada del flujo de código de autorización. Hay dos comportamientos que importan a cualquiera que cree un cliente o una interfaz de inicio de sesión contra él.

### Emisor en la respuesta (RFC 9207) {#issuer-in-the-response-rfc-9207}

Cada redirección de vuelta al `redirect_uri` del cliente lleva un parámetro de consulta `iss` con el emisor, tanto si tiene éxito (junto a `code` y `state`) como si hay error (junto a `error`, `error_description` y `state`). Lo mismo se aplica a la redirección de error cuando un usuario deniega el consentimiento en `/consent`. El documento de descubrimiento lo anuncia con `authorization_response_iss_parameter_supported: true`. Un cliente que se comunica con varios servidores de autorización debe comparar `iss` con el emisor con el que inició el flujo, que es lo que neutraliza el ataque de confusión (mix-up); los clientes que ignoran el parámetro no se ven afectados. Los errores que se producen antes de conocer un `redirect_uri` de confianza (`client_id` desconocido, un URI de redirección no registrado) se devuelven como cuerpo de error JSON, no como redirección, por lo que no llevan `iss`.

### `prompt` y `max_age` {#prompt-and-max_age}

| Solicitud | Comportamiento |
|---|---|
| `prompt=login` | Se cierra la sesión existente y se envía al usuario a `/login` para que vuelva a autenticarse. El valor `login` se elimina del `returnUrl` para que el nuevo inicio de sesión no se vea obligado a volver a autenticarse en bucle; `consent` permanece y se pide después del inicio de sesión. En una [solicitud enviada (pushed)](par), el prompt va en la carga almacenada, y el bucle se rompe exigiendo que el `auth_time` de la sesión sea igual o posterior al momento en que se envió la solicitud (en un inicio de sesión a través de un proveedor de identidad, el momento en que ese inicio de sesión se completó aquí) |
| `prompt=select_account` | Se trata como `prompt=login`: el servidor mantiene una sesión por navegador, así que la elección de cuenta es la pantalla de inicio de sesión |
| `prompt=create` | Un usuario no autenticado se envía a `/login/register` en lugar de al formulario de inicio de sesión. Una sesión existente simplemente continúa |
| `prompt=consent` | La pantalla de consentimiento se muestra aunque una concesión almacenada satisfaga la solicitud, una vez por solicitud (el marcador de satisfecho es de un solo uso) |
| `prompt=none` | Nunca se muestra ninguna interfaz. El servidor responde con una redirección que lleva `login_required` (sin sesión), `interaction_required` (se necesita una verificación adicional de MFA o una inscripción) o `consent_required` (se necesita consentimiento) |
| `max_age=N` | Si el `auth_time` de la sesión tiene más de `N` segundos, falta, o el proveedor de identidad que inició la sesión [no lo indicó](#a-provider-that-does-not-say-when-it-authenticated-the-user), el usuario se vuelve a autenticar exactamente igual que con `prompt=login`. `max_age=0` siempre vuelve a autenticar. Cuando se envía al usuario a iniciar sesión, `max_age` se elimina del `returnUrl`, para que el inicio de sesión siguiente no se pida dos veces |

`prompt=none` combinado con cualquier otro valor se rechaza con `invalid_request`, igual que cualquier valor distinto de `none`, `login`, `consent`, `select_account` y `create`. El host integrable `Authagonal.Protocol` trata `prompt=login`, `select_account`, `none` y `max_age` de la misma forma, pero no tiene interfaz de consentimiento, así que responde a `prompt=consent` con `consent_required`.

### Inicios de sesión a través de un proveedor de identidad {#sign-ins-through-an-identity-provider}

Cuando authorize envía al usuario a una conexión SAML u OIDC, `prompt=login` y `max_age` van con la solicitud. Un AuthnRequest SAML lleva `ForceAuthn="true"` para cualquiera de los dos. Una solicitud de autorización OIDC al IdP de origen lleva `max_age=N` para un `max_age`, y `prompt=login` para un `prompt=login` o un `max_age=0`. Un `prompt=login` sin `max_age` propio envía además `max_age=0`, que OIDC Core considera equivalente, para que el proveedor tenga que indicar `auth_time`. Llegan a los endpoints de federación en el `returnUrl` como `upstream_reauth` y `upstream_age_limit`, así que una interfaz de inicio de sesión personalizada debe pasar el `returnUrl` sin cambios. En una [solicitud enviada (pushed)](par), el servidor comprueba además por sí mismo la exigencia enviada.

El `auth_time` de la sesión, y por tanto el del token de ID, es el momento en que el proveedor dice que autenticó al usuario: el `AuthnInstant` de la aserción, o el `auth_time` del id_token del IdP de origen. Un valor posterior al momento actual se interpreta como el momento actual. Uno ausente también, cuando la solicitud no pide ni `prompt=login` ni `max_age`, o cuando la conexión lo acepta ([más abajo](#a-provider-that-does-not-say-when-it-authenticated-the-user)). Una fracción o una cadena numérica se redondea hacia abajo; un valor que no es un número se rechaza con `login_required` cuando la solicitud llevaba cualquiera de los dos parámetros, y en caso contrario se lee como ausente. Completar un segundo factor aquí no lo mueve.

Si ese momento es demasiado antiguo para la solicitud (más de 5 minutos para `prompt=login`, más de `max_age` más 5 minutos para `max_age`, donde los 5 minutos cubren las diferencias de reloj), no se crea ninguna sesión, y el cliente recibe `error=login_required` en su URI de redirección.

#### Un proveedor que no dice cuándo autenticó al usuario {#a-provider-that-does-not-say-when-it-authenticated-the-user}

Un id_token del IdP de origen sin `auth_time`, o una aserción sin `AuthnInstant`, no puede responder a `prompt=login` ni a `max_age`: no se crea ninguna sesión y el cliente recibe `error=login_required`, tanto en el callback del proveedor como al reanudar una solicitud enviada (PAR). Una sesión iniciada por un proveedor así tampoco responde a un `max_age` posterior: se envía al usuario a iniciar sesión de nuevo, y entonces el proveedor tiene que indicar el momento. Una solicitud sin ninguno de los dos parámetros no se ve afectada.

- [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) envía `auth_time` solo cuando se añade al registro de la aplicación como claim opcional. Añádalo.
- [Google](https://developers.google.com/identity/openid-connect/reference) envía `auth_time` solo cuando la solicitud de autorización lo pide en el parámetro `claims`, que Authagonal no añade, y no documenta ni `prompt=login` ni `max_age`. Si los clientes que envían alguno de los dos deben poder iniciar sesión a través de Google, active `AllowUnstatedAuthTime` en esa conexión.

`AllowUnstatedAuthTime` se establece por conexión, OIDC o SAML, y está desactivado por defecto. Cuando está activado, se acepta que falte el momento y `auth_time` es el momento en que el inicio de sesión se completó aquí. Eso no demuestra que el proveedor haya vuelto a autenticar al usuario, así que un cliente que envía `prompt=login` o `max_age` no obtiene esa garantía de esa conexión. Un momento que el proveedor sí indica se sigue comprobando. Establézcalo al crear la conexión, después mediante la [API de administración](admin-api), o en la configuración, cuyo valor se escribe en cada arranque. Una sesión creada mientras estaba activado conserva esa excepción hasta que termina.

Sin ninguno de los dos parámetros no se pide nada al proveedor, y `auth_time` sigue siendo el momento que informa el proveedor: cuando el proveedor reutilizó su propia sesión, puede tener horas o días de antigüedad. El servidor no tiene una antigüedad máxima predeterminada para un cliente. Un cliente que compruebe `auth_time` contra un límite propio debería enviar ese límite como `max_age`.

## Crear una interfaz de inicio de sesión personalizada {#building-a-custom-login-ui}

La SPA predeterminada (`login-app/`) es una implementación de esta API. Para crear la suya:

1. Sirva su interfaz en las rutas `/login`, `/forgot-password`, `/reset-password`, `/consent`, `/device`
2. El endpoint de autorización redirige a los usuarios no autenticados a `/login?returnUrl={encoded-authorize-url}`
3. Tras un inicio de sesión correcto (cookie establecida), redirija al usuario al `returnUrl`
4. Los enlaces de restablecimiento de contraseña usan `{Issuer}/login/reset-password?p={token}` (la SPA de inicio de sesión se monta en `/login`), seguido de `&returnUrl=...` o `&continue_client=...` cuando la solicitud llegó con un inicio de sesión (véase [Contraseña olvidada](#forgot-password)). Consérvelo en sus enlaces para volver a iniciar sesión y para volver a pedirlo
5. Conserve `returnUrl`, `continue_client` y el `client_id` de la página de dispositivo en sus propios enlaces, incluido el `returnUrl` con el que envía a iniciar sesión a una persona sin sesión. Los [conjuntos de marca](branding#how-a-page-finds-its-client) encuentran el cliente por ellos
6. El error de un proveedor OIDC al regresar llega a `/login?error=oidc_error&error_description=...`, con el `returnUrl` del inicio de sesión cuando el host tiene [conjuntos de marca](branding#branding-sets), el inicio de sesión lo tenía y el `state` devuelto coincide con la cookie del navegador

Su interfaz debe servirse desde el **mismo origen** que la API porque:
- La autenticación por cookie usa `SameSite=Lax` + `HttpOnly`
- El endpoint de autorización redirige a `/login` (relativo)
- Los enlaces de restablecimiento usan `{Issuer}/login/reset-password`

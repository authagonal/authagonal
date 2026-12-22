---
layout: default
title: Personalización de marca
locale: es
---

# Personalización de marca de la interfaz de inicio de sesión

La SPA de inicio de sesión se configura en tiempo de ejecución mediante un archivo `branding.json` servido desde la raíz web. No hace falta recompilar: basta con montar su configuración y sus recursos.

## Cómo funciona {#how-it-works}

Al arrancar, la SPA obtiene `/branding.json`. Si el archivo no existe o no es accesible, se usan los valores por defecto. (Un servidor host también puede incrustar la configuración como carga de arranque `<script type="application/json" id="authagonal-boot">`; si está presente, la SPA la lee en lugar de descargarla). La configuración controla:

- El nombre de la aplicación (se muestra en el encabezado y en el título de la página)
- La imagen del logotipo, con un «chip» de fondo opcional por modo
- El color principal (botones, enlaces, anillos de foco), con una variante opcional para el modo oscuro
- Los colores de fondo de la página y de la tarjeta, por modo
- La visibilidad de los enlaces de contraseña olvidada y de registro
- El modo oscuro por defecto (claro / seguir al sistema operativo / oscuro)
- Las opciones del selector de idioma
- El pie «Con la tecnología de Authagonal»
- CSS personalizado para una personalización más profunda

Un host con varias aplicaciones puede dar a un cliente OAuth su propio aspecto con un [conjunto de marca](#branding-sets).

## Nombre de la organización {#organisation-name}

En un host multiinquilino que resuelve una organización para la solicitud (p. ej., un dominio personalizado fijado
a un cliente), la carga `authagonal-boot` puede llevar un tercer miembro junto a `branding` y
`providers`:

```json
{
  "branding": { "appName": "Acme Corp", "...": "..." },
  "providers": {
    "providers": [
      { "connectionId": "acme-idp", "name": "Acme IdP", "loginUrl": "/oidc/acme-idp/login", "type": "oidc", "iconUrl": null }
    ],
    "autoChallenge": null,
    "turnstileSiteKey": null
  },
  "organization": { "id": "org_123", "slug": "widgets-inc", "name": "Widgets Inc" }
}
```

`organization` es `null` (o el miembro no está presente) cuando la solicitud no se resolvió a ninguna organización:
un despliegue de un solo inquilino, o uno sin un dominio personalizado fijado para este host. La biblioteca resuelve por sí misma la organización de una solicitud anónima previa a la autenticación, en el orden descrito en [Organizaciones](organizations#organizations-on-the-login-page): primero una fijación de host autoritativa, después la organización de la solicitud de autorización y luego una restricción de cliente con una sola entrada. Un host con su propia resolución previa a la autenticación (Authagonal Cloud fija una por dominio personalizado) establece esa fijación mediante `ITenantContext` (`OrganizationId` junto con `OrganizationIdIsAuthoritative`), que `LoginBootPayloadBuilder.BuildAsync` resuelve a través de `PreAuthOrganizationResolver`, o construye por sí mismo un registro `LoginBootPayload` y lo pasa a `LoginBootPayloadBuilder.InjectIntoShell`. `BuildAsync` no recibe ningún argumento de organización.

Cuando `organization.name` está presente y difiere de `branding.appName`, leído después de combinar el [conjunto de marca](#branding-sets) y la personalización de marca de la organización, si los hay (sin distinguir mayúsculas y minúsculas y sin
espacios en los extremos, para que una organización con el mismo nombre que el inquilino no produzca «Acme / Iniciando
sesión en Acme»), la tarjeta de inicio de sesión muestra un subtítulo bajo el encabezado: «Iniciando sesión en {name}»
(`data-testid="login-org-name"`, clave i18n `login.signingInTo`). Se muestra una sola vez, en el encabezado compartido
de `AuthLayout`, de modo que todas las rutas que se montan a través de él (inicio de sesión, registro, contraseña
olvidada y restablecimiento de contraseña, las páginas de desafío y de configuración inicial de MFA, la página de dispositivo, el
consentimiento y el consentimiento de agentes, las concesiones y la cuenta) lo muestran de forma idéntica. No se muestra
nada, y el encabezado conserva su espaciado normal, cuando `organization` no está presente, es `null` o su nombre
coincide con `branding.appName`.

## Personalización de marca de la organización {#organisation-branding}

Cuando la solicitud se resuelve a una organización, su `BrandingJson` se combina campo a campo sobre la personalización de marca que hay debajo: la del inquilino, con el [conjunto de marca](#branding-sets) del cliente encima cuando la página tiene uno. El resultado es el miembro `branding` de la carga de arranque. Un campo nulo o ausente hereda el valor de debajo, las claves desconocidas se ignoran, un valor del tipo equivocado conserva el valor de debajo para esa clave, `languages` sustituye la lista de debajo, y un documento mal formado no cambia nada. Una organización no puede establecer `showRegistration`. Las reglas están en [Organizaciones](organizations#organization-branding) (`OrganizationBranding.Merge`).

El servidor independiente construye la carga de arranque con `LoginBootPayloadBuilder` para las rutas de inicio de sesión (`/login`, `/accept-invite` y las demás rutas de la SPA; la raíz `/` se sirve como el `index.html` simple, sin carga, por lo que no muestra ninguna organización), y `MapAuthagonalLoginFallback()` la incorpora como `<script type="application/json" id="authagonal-boot">` justo antes de `</head>`. `branding.json` se vuelve a leer en cada solicitud, así que una edición del archivo montado se aplica de inmediato; un archivo ausente o mal formado se trata como `{}` (con una advertencia si está mal formado). Si algo falla, se sirve el `index.html` simple y la SPA obtiene `/branding.json` como antes.

## Personalización de marca de la organización en los correos de invitación {#organisation-branding-in-invitation-emails}

`Organization.BrandingJson` es un objeto JSON que pertenece al host. Además de la página de inicio de sesión ([arriba](#organisation-branding)), la biblioteca lo lee en el correo de invitación (`IEmailService.SendUserInviteEmailAsync`, consulte [Organizaciones](organizations#inviting-people)). Para una invitación a una organización, el remitente integrado toma de él `appName`, `logoUrl` y `primaryColor`, campo a campo, sobre los valores predeterminados del propio correo: `Authagonal`, sin logotipo y `#2563eb` (los valores predeterminados de la aplicación de inicio de sesión). Un campo ausente, vacío o que no sea una cadena se considera sin definir; un logotipo debe ser una URL `https` absoluta y un color un color CSS sencillo (hexadecimal, `rgb()`/`hsl()` o una palabra clave); de lo contrario también se considera sin definir. El JSON mal formado se ignora: una invitación nunca se rechaza por la personalización de marca de una organización.

El asunto es el título localizado de la invitación y el nombre de la aplicación, el cuerpo nombra la organización y cada valor se codifica como HTML. Una invitación simple (sin organización) usa los valores predeterminados y nombra al remitente (`Email:SenderName`, si no `Authagonal`).

Un host con su propio `IEmailService` no se ve afectado. El `SendUserInviteEmailAsync` predeterminado de la interfaz envía el correo de restablecimiento de contraseña con el enlace de aceptación; sobrescríbalo para enviar una invitación con su propia marca. La página que abre el enlace, `/accept-invite`, forma parte de la aplicación de inicio de sesión y toma el `branding.json` del inquilino, con la organización que nombra su parámetro `organization` combinada encima ([arriba](#organisation-branding)). El enlace integrado no nombra ningún cliente, así que la página no tiene [conjunto de marca](#branding-sets).

## Conjuntos de marca {#branding-sets}

Un conjunto de marca es un conjunto con nombre de personalización de marca para las páginas de inicio de sesión. Un host define los conjuntos que necesita, y cada cliente OAuth nombra como máximo uno. Muchos clientes pueden compartir un conjunto. Quien inicia sesión en un cliente que nombra un conjunto ve las páginas de inicio de sesión con él.

Ninguna página se ve distinta hasta que existe un conjunto y un cliente lo nombra. Un conjunto no cambia ningún correo.

### Definir un conjunto y nombrarlo {#define-a-set-and-name-it}

Un conjunto tiene un nombre y un documento de personalización de marca con la misma forma que `branding.json`. Defina los conjuntos en la [configuración](configuration#branding-sets) o mediante la [API de administración](admin-api#branding-sets). Un cliente nombra su conjunto en `BrandingSet` (configuración) o `brandingSet` (API de administración):

```json
{
  "BrandingSets": [
    { "Name": "reader", "Branding": { "appName": "Reader", "primaryColor": "#0f766e" } },
    { "Name": "planner", "Branding": { "appName": "Planner", "primaryColor": "#7c3aed" } }
  ],
  "Clients": [
    { "ClientId": "reader-web", "BrandingSet": "reader" },
    { "ClientId": "planner-web", "BrandingSet": "planner" }
  ]
}
```

Un nombre tiene de 1 a 64 letras ASCII, dígitos, `-`, `_` y `.`, y empieza por una letra o un dígito. Los nombres distinguen mayúsculas de minúsculas: `reader` y `Reader` son dos conjuntos. El registro dinámico de clientes no puede dar un conjunto a un cliente.

### Las tres capas {#the-three-layers}

La personalización de marca de una página se construye campo a campo, en este orden:

1. la personalización de marca del inquilino (`branding.json`);
2. después, el conjunto del cliente;
3. después, la de la [organización](#organisation-branding).

Una capa posterior gana en cada campo que establece. Un campo nulo o ausente hereda. `languages` sustituye la lista entera.

Por ejemplo:

| Campo | Inquilino | Conjunto `reader` | Organización | La página muestra |
|---|---|---|---|---|
| `appName` | `Acme Corp` | `Reader` | | `Reader` |
| `primaryColor` | `#1a56db` | `#0f766e` | | `#0f766e` |
| `logoUrl` | `/branding/acme.svg` | `/branding/reader.svg` | `/branding/widgets.svg` | `/branding/widgets.svg` |
| `supportEmail` | `help@acme.com` | | | `help@acme.com` |

La línea «Iniciando sesión en {organisation}» sigue su [regla habitual](#organisation-name), comparada con el `appName` combinado, aquí `Reader`.

### Qué puede establecer un conjunto {#what-a-set-may-set}

Un conjunto puede establecer todos los campos que puede establecer `branding.json`, los 19 de [Opciones](#options):

`appName`, `logoUrl`, `primaryColor`, `supportEmail`, `showForgotPassword`, `showRegistration`, `customCssUrl`, `welcomeTitle`, `welcomeSubtitle`, `languages`, `poweredBy`, `darkMode`, `lightBg`, `lightCardBg`, `darkBg`, `darkCardBg`, `darkPrimaryColor`, `lightLogoBg`, `darkLogoBg`.

Eso incluye `showRegistration`, que una organización sigue sin poder establecer. Cualquier otra clave se guarda con el conjunto y no tiene efecto. Los colores del correo están entre ellas.

### Cómo encuentra una página su cliente {#how-a-page-finds-its-client}

Una página de inicio de sesión lee su cliente de su propia dirección. Usa el primero de estos que esté presente:

1. el `client_id` de su `returnUrl`;
2. su propio parámetro `client_id` (el inicio de sesión de un dispositivo);
3. su parámetro `continue_client` (un enlace de un correo).

El primero presente decide. Si ese cliente es desconocido, está deshabilitado o no nombra ningún conjunto, la página no tiene conjunto y no se prueba con el siguiente. La organización se determina igual que sin conjuntos.

Un conjunto no es privado: cualquiera que conozca un identificador de cliente puede abrir una página de inicio de sesión con su conjunto.

El conjunto llega a la página en la carga `authagonal-boot`. El servidor independiente la envía en todas las rutas de inicio de sesión excepto la raíz `/`. Un host que sirve él mismo la aplicación de inicio de sesión necesita esa carga, de `LoginBootPayloadBuilder`, para mostrar conjuntos.

### Qué páginas conservan el cliente {#which-pages-keep-the-client}

El cliente del inicio de sesión lo acompaña en:

- las páginas de inicio de sesión, registro y contraseña olvidada, y los enlaces entre ellas;
- las páginas de desafío y de configuración de MFA, y la página de consentimiento;
- el enlace de restablecimiento de contraseña enviado por correo. La página de restablecimiento conserva el inicio de sesión en sus enlaces para iniciar sesión y para volver a pedirlo;
- las direcciones `/login` a las que lleva un enlace de confirmación de correo, incluidas las fallidas, y el enlace de inicio de sesión de su propia página pequeña;
- el regreso de un inicio de sesión externo que tiene un `returnUrl`, incluido el error de un proveedor OIDC, como un inicio de sesión cancelado;
- el `verification_uri_complete` de un dispositivo. Lleva `client_id` cuando el cliente nombra un conjunto, y la página de dispositivo lo conserva durante el inicio de sesión.

Estas no reciben la marca del cliente:

- un código de dispositivo escrito en `verification_uri`. Esa persona no ha nombrado ningún cliente, y buscar el código antes del inicio de sesión permitiría a cualquiera probar códigos;
- un restablecimiento de contraseña pedido, o una cuenta registrada, en una página que solo tiene `continue_client`. El enlace enviado por correo (para restablecer la contraseña o confirmar la dirección) arrastra un `returnUrl`, y esa página no tiene ninguno;
- la página de consentimiento de agentes, salvo que su `returnUrl` nombre un cliente. El identificador de su ruta es el del agente, no el de la aplicación;
- `/account` y `/grants` abiertas por sí solas;
- la pequeña página del servidor que abre un enlace de confirmación de correo, que no tiene personalización de marca;
- un host que sirve la aplicación de inicio de sesión sin la carga de arranque.

### Cuando no se puede obtener un conjunto {#when-a-set-cannot-be-had}

Un conjunto nunca impide una página. La página se sirve con la personalización de marca del inquilino, o la de la organización, cuando:

- el cliente es desconocido o está deshabilitado, o no nombra ningún conjunto;
- el cliente nombra un conjunto que no existe. El registro tiene una advertencia que nombra el conjunto;
- un almacén falla, o no ha respondido en dos segundos. El registro tiene una advertencia.

Un valor del tipo equivocado dentro de un conjunto conserva el valor de debajo para ese campo, con una advertencia que nombra el conjunto.

El almacén de conjuntos, `IBrandingSetStore` (`Authagonal.Core.Stores`), es opcional. Los proveedores de Azure, AWS y SQL registran uno, y sus almacenes de clientes conservan el nombre del conjunto. Un host con su propio proveedor que quiera conjuntos registra esa interfaz y conserva `OAuthClient.BrandingSet` en su almacén de clientes. Un host cuyo propio proveedor no registra ninguno arranca y funciona como antes: las páginas no tienen conjunto, las rutas de administración responden `501` y la sección `BrandingSets` se ignora con una advertencia.

### Deshacerlo {#undo-it}

- **Un cliente.** Envíe `"brandingSet": ""` o `null` en un `PUT` al [cliente](admin-api#clients). En la configuración, establezca `"BrandingSet": ""`; quitar la clave conserva el valor guardado. Una entrada de `Clients` en la configuración que nombre un conjunto lo vuelve a poner en el siguiente arranque, así que cámbiela también allí.
- **Un conjunto.** `DELETE /api/v1/branding-sets/{name}`. Los clientes que lo nombran conservan el nombre y vuelven a la personalización de marca del inquilino. Un conjunto nuevo con ese nombre se les vuelve a aplicar. Quítelo también de la sección `BrandingSets`, o volverá en el siguiente arranque.

Un cambio hecho mediante la API de administración se ve en la siguiente página servida, sin reiniciar.

## Configuración {#configuration}

Coloque un archivo `branding.json` en el directorio `wwwroot/` (o móntelo en el contenedor Docker):

```json
{
  "appName": "Acme Corp",
  "logoUrl": "/branding/logo.svg",
  "primaryColor": "#1a56db",
  "darkPrimaryColor": "#3b82f6",
  "darkMode": "auto",
  "supportEmail": "help@acme.com",
  "showForgotPassword": true,
  "customCssUrl": "/branding/custom.css"
}
```

### Opciones {#options}

| Propiedad | Tipo | Valor por defecto | Descripción |
|---|---|---|---|
| `appName` | `string` | `"Authagonal"` | Se muestra en el encabezado y en el título de la pestaña del navegador |
| `logoUrl` | `string \| null` | `null` | URL de una imagen de logotipo. Si se establece, sustituye al encabezado de texto. |
| `primaryColor` | `string` | `"#2563eb"` | Color hexadecimal para botones, enlaces e indicadores de foco |
| `supportEmail` | `string \| null` | `null` | Correo de contacto de soporte (reservado para uso futuro) |
| `showForgotPassword` | `boolean` | `true` | Muestra u oculta el enlace «¿Olvidaste tu contraseña?» en la página de inicio de sesión |
| `showRegistration` | `boolean` | `false` | Muestra u oculta el enlace de registro de autoservicio |
| `customCssUrl` | `string \| null` | `null` | URL de un archivo CSS personalizado que se carga después de los estilos por defecto |
| `welcomeTitle` | `LocalizedString` | `null` | Saludo opcional que se muestra bajo el encabezado en las páginas de autenticación (cadena simple o `{ "en": "...", "de": "..." }`). Si no se establece, no se muestra nada. |
| `welcomeSubtitle` | `LocalizedString` | `null` | Línea opcional bajo `welcomeTitle`, con la misma forma. Si no se establece, no se muestra nada. |
| `languages` | `array \| null` | `null` | Opciones del selector de idioma (`[{ "code": "en", "label": "English" }, ...]`). `null` muestra todos los idiomas incluidos excepto las configuraciones regionales de fantasía (consulte [Localización](localization)). |
| `poweredBy` | `boolean` | `true` | Muestra u oculta el pie «Con la tecnología de Authagonal» en las páginas de autenticación |
| `darkMode` | `"off" \| "auto" \| "force"` | `"auto"` | Tema por defecto cuando el visitante no ha elegido uno: `"off"` (solo claro), `"auto"` (sigue la preferencia del sistema operativo), `"force"` (siempre oscuro). El selector de tema del visitante sigue prevaleciendo. |
| `lightBg` | `string \| null` | `null` | Color de fondo de la página en modo claro |
| `lightCardBg` | `string \| null` | `null` | Color de fondo de la tarjeta o formulario en modo claro |
| `darkBg` | `string \| null` | `null` | Color de fondo de la página en modo oscuro |
| `darkCardBg` | `string \| null` | `null` | Color de fondo de la tarjeta o formulario en modo oscuro |
| `darkPrimaryColor` | `string \| null` | `null` | Sustituye a `primaryColor` en modo oscuro |
| `lightLogoBg` | `string \| null` | `null` | Fondo del chip del logotipo en modo claro (consulte más abajo) |
| `darkLogoBg` | `string \| null` | `null` | Fondo del chip del logotipo en modo oscuro (consulte más abajo) |

Los valores de color deben ser un color hexadecimal (`#rgb`, `#rrggbb`, `#rrggbbaa`) o una expresión `rgb()`/`rgba()`/`hsl()`/`hsla()`; cualquier otra cosa se ignora. Los colores por modo se inyectan como una regla `<style id="branding-theme-vars">` después de los estilos incluidos: los valores `light*` en `:root:where(:not(.dark))`, de modo que nunca se aplican en modo oscuro; los valores oscuros en `.dark`; y `primaryColor` en `:root`, ya que es el color base de ambos modos. `:where()` no añade especificidad, así que `customCssUrl` sigue sustituyéndolos todos.

### Chip de fondo del logotipo {#logo-background-chip}

Si su logotipo tiene un diseño blanco o transparente, puede desaparecer sobre la tarjeta clara. Establezca `lightLogoBg` y/o `darkLogoBg` para mostrar el logotipo dentro de un «chip» redondeado y con relleno con ese color de fondo:

```json
{
  "logoUrl": "/branding/logo.svg",
  "lightLogoBg": "#1c1e22",
  "darkLogoBg": "#1c1e22"
}
```

El chip (un contenedor `data-auth="logo-chip"` controlado por la variable CSS `--auth-logo-bg`) solo recibe su relleno y su fondo cuando se configura un fondo de logotipo, de modo que los inquilinos que no lo establecen ven el logotipo pegado a la tarjeta exactamente igual que antes. Los dos campos son independientes: establezca solo `lightLogoBg` para mostrar el logotipo en un chip en modo claro y dejarlo sin chip en modo oscuro.

## Ejemplo con Docker {#docker-example}

Monte sus archivos de marca en el contenedor:

```bash
docker run -p 8080:8080 \
  -v ./my-branding/branding.json:/app/wwwroot/branding.json \
  -v ./my-branding/logo.svg:/app/wwwroot/branding/logo.svg \
  -v ./my-branding/custom.css:/app/wwwroot/branding/custom.css \
  -e Storage__ConnectionString="..." \
  -e Issuer="https://auth.example.com" \
  authagonal
```

O con docker-compose:

```yaml
services:
  authagonal:
    build: .
    ports:
      - "8080:8080"
    volumes:
      - ./my-branding/branding.json:/app/wwwroot/branding.json
      - ./my-branding/assets:/app/wwwroot/branding
    environment:
      - Storage__ConnectionString=...
      - Issuer=https://auth.example.com
```

## CSS personalizado {#custom-css}

La opción `customCssUrl` carga una hoja de estilos adicional después de los estilos por defecto, de modo que sus reglas tienen prioridad. Resulta útil para cambiar las fuentes, ajustar el espaciado o volver a dar estilo a elementos concretos. La URL debe ser del mismo origen (las URL relativas como `/branding/custom.css` sirven); las hojas de estilos de otro origen se omiten sin aviso.

### Propiedades personalizadas de CSS {#css-custom-properties}

La interfaz de inicio de sesión expone varias propiedades personalizadas de CSS para un control detallado:

| Propiedad | Valor por defecto | Descripción |
|---|---|---|
| `--brand-primary` | `#2563eb` | Color principal para botones, enlaces y anillos de foco |
| `--auth-bg` | `#f3f4f6` | Color de fondo de la página |
| `--auth-card-bg` | `#ffffff` | Color de fondo de la tarjeta o formulario |
| `--auth-logo-bg` | `transparent` | Fondo del chip del logotipo (el relleno del chip solo aparece cuando se configura un fondo de logotipo) |
| `--auth-radius` | `0.5rem` | Radio del borde de la tarjeta de autenticación |
| `--auth-font` | *(heredada; pila de fuentes del sistema)* | Familia tipográfica de la tarjeta de autenticación |
| `--auth-heading` | `#111827` | Color del texto de los encabezados |

Estas variables de color se corresponden directamente con campos de configuración (`primaryColor`, `lightBg`/`darkBg`, `lightCardBg`/`darkCardBg`, `lightLogoBg`/`darkLogoBg`), así que prefiera la configuración para cambios de color sencillos y reserve el CSS personalizado para todo lo demás.

Sustitúyalas en su CSS personalizado:

```css
:root {
  --brand-primary: #059669;
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

La interfaz de inicio de sesión usa Tailwind CSS. El CSS personalizado puede dirigirse a elementos HTML estándar y a clases de utilidad de Tailwind. Los componentes de interfaz exportados (`Button`, `Input`, `Card`, `Alert`, etc.) usan Tailwind internamente.

## Modo oscuro {#dark-mode}

La SPA de inicio de sesión incluye los temas claro, oscuro y **del sistema**. El selector de tema siempre está visible en el diseño. La elección del usuario se guarda en `localStorage` bajo la clave `auth-theme`.

### Cómo funciona {#how-it-works-1}

- **Valor por defecto**: hasta que el visitante elige un tema, la opción de marca `darkMode` fija el valor por defecto: `"off"` (claro), `"auto"` (del sistema, el valor por defecto) o `"force"` (oscuro). En cuanto el visitante usa el selector, su elección siempre prevalece.
- **Detección**: cuando el tema es «del sistema», la SPA observa `window.matchMedia('(prefers-color-scheme: dark)')` y vuelve a aplicar el tema automáticamente cuando cambia la preferencia del sistema operativo.
- **Aplicación**: la SPA activa o desactiva una clase `.dark` en `<html>`. La variante oscura de Tailwind (`&:where(.dark, .dark *)`) activa los estilos oscuros compilados en cada componente.
- **Persistencia**: las elecciones explícitas «claro», «oscuro» o «del sistema» se guardan en `localStorage`.

### Variables CSS {#css-variables}

Los valores claros se declaran en `:root`; las sustituciones del modo oscuro se limitan a `.dark`, de modo que la marca del inquilino en `customCssUrl` siempre tiene prioridad cuando se proporciona.

| Variable | Claro | Oscuro |
|---|---|---|
| `--auth-bg` | `#f3f4f6` (o `lightBg`) | `#030712` (o `darkBg`) |
| `--auth-card-bg` | `#ffffff` (o `lightCardBg`) | `#111827` (o `darkCardBg`) |
| `--auth-heading` | `#111827` | `#f9fafb` |
| `--auth-logo-bg` | `transparent` (o `lightLogoBg`) | `transparent` (o `darkLogoBg`) |
| `--brand-primary` | `#2563eb` (o `primaryColor`) | el valor claro (o `darkPrimaryColor`) |

### Desactivación o sustitución {#disabling-or-overriding}

La marca del inquilino siempre prevalece. Para imponer un único tema, establezca sus propios valores en `customCssUrl`:

```css
/* Force dark palette regardless of user choice */
:root {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
.dark {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

Para eliminar por completo el selector de tema, use la vía del paquete npm, importe `AuthLayout` y renderice sin el selector, o cree un fork de la SPA.

### Atributos de datos {#data-attributes}

Todos los elementos del formulario de inicio de sesión tienen atributos `data-auth` para seleccionarlos con CSS y para la automatización de pruebas:

| Atributo | Elemento |
|---|---|
| `data-auth="page"` | Contenedor principal de la página |
| `data-auth="header"` | Sección del encabezado |
| `data-auth="logo-chip"` | Contenedor de la imagen del logotipo (con relleno solo cuando se establece un fondo de logotipo) |
| `data-auth="logo"` | Imagen del logotipo |
| `data-auth="app-name"` | Encabezado con el nombre de la aplicación |
| `data-auth="welcome-title"` / `data-auth="welcome-subtitle"` | Las líneas opcionales `welcomeTitle` / `welcomeSubtitle` (solo presentes cuando se establecen) |
| `data-auth="content"` | Área de contenido principal |
| `data-auth="languages"` | Selector de idioma |
| `data-auth="language-trigger"` | Botón que abre el selector de idioma |
| `data-auth="theme-toggle"` | Selector de tema claro/del sistema/oscuro |
| `data-auth="powered-by"` | Pie «Con la tecnología de Authagonal» |
| `data-auth="login-form"`, `"email-field"`, `"password-field"`, `"submit-button"` | El formulario de inicio de sesión y sus partes (solo en la página de inicio de sesión) |

Selecciónelos en su CSS personalizado:

```css
[data-auth="header"] {
  background: linear-gradient(135deg, #667eea, #764ba2);
}
```

### Ejemplo: fondo y fuente personalizados {#example-custom-background-and-font}

```css
/* custom.css */
body {
  font-family: 'Inter', sans-serif;
  background-color: #0f172a;
}
```

## Niveles de personalización {#customization-tiers}

| Nivel | Qué hace usted | Vía de actualización |
|---|---|---|
| **Solo configuración** | Monta `branding.json` + logotipo | Sin fricción: actualice la imagen Docker y conserve sus montajes |
| **Configuración + CSS** | Añade `customCssUrl` con sustituciones de estilo | Igual: las clases CSS son estables |
| **Paquete npm** | `npm install @authagonal/login`, personaliza `branding.json` y compila en `wwwroot/` | Actualizable: `npm update` descarga las versiones nuevas |
| **Fork de la SPA** | Clona `login-app/`, modifica el código fuente y compila su propia versión | La interfaz es suya; las actualizaciones del servidor son independientes |
| **Escribir la suya propia** | Crea un frontend completamente personalizado sobre la API de autenticación | Control total; consulte [API de autenticación](auth-api) para el contrato |

Consulte `demos/custom-server/` para ver un ejemplo funcional con marca personalizada (tema verde, «Acme Corp»).

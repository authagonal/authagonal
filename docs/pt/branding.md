---
layout: default
title: Personalização da marca
locale: pt
---

# Personalizar a marca da interface de início de sessão

A SPA de início de sessão é configurável em tempo de execução através de um ficheiro `branding.json` servido a partir da raiz web. Não é necessário recompilar; basta montar a sua configuração e os seus recursos.

## Como funciona {#how-it-works}

No arranque, a SPA obtém `/branding.json`. Se o ficheiro não existir ou estiver inacessível, são usadas as predefinições. (Um servidor anfitrião também pode incorporar a configuração como payload de arranque `<script type="application/json" id="authagonal-boot">`; quando presente, a SPA lê-o em vez de fazer o pedido.) A configuração controla:

- O nome da aplicação (apresentado no cabeçalho e no título da página)
- A imagem do logótipo, com um "chip" de fundo opcional por modo
- A cor principal (botões, hiperligações, anéis de foco), com uma variante opcional para o modo escuro
- As cores de fundo da página e do cartão, por modo
- A visibilidade das hiperligações de recuperação da palavra-passe e de registo
- O modo escuro predefinido (claro / seguir o SO / escuro)
- As opções do seletor de idioma
- O rodapé "Com tecnologia da Authagonal"
- CSS personalizado para um estilo mais aprofundado

Um anfitrião com várias aplicações pode dar a um cliente OAuth o seu próprio aspeto com um [conjunto de personalização](#branding-sets).

## Nome da organização {#organisation-name}

Num anfitrião multi-inquilino que resolve uma organização para o pedido (por exemplo, um domínio personalizado associado
a um cliente), o payload `authagonal-boot` pode transportar um terceiro membro, a par de `branding` e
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

`organization` é `null` (ou o membro está ausente) quando o pedido não resolveu nenhuma organização:
uma implementação de inquilino único, ou uma sem associação de domínio personalizado para este anfitrião. A biblioteca resolve, ela própria, a organização de um pedido anónimo anterior à autenticação, pela ordem descrita em [Organizações](organizations#organizations-on-the-login-page): primeiro uma associação de anfitrião com autoridade, depois a organização do pedido de autorização e, por fim, uma restrição de cliente com uma única entrada. Um anfitrião com a sua própria resolução anterior à autenticação (o Authagonal Cloud associa uma por domínio personalizado) define essa associação através do `ITenantContext` (`OrganizationId` com `OrganizationIdIsAuthoritative`), que o `LoginBootPayloadBuilder.BuildAsync` resolve através do `PreAuthOrganizationResolver`, ou constrói ele próprio um registo `LoginBootPayload` e passa-o ao `LoginBootPayloadBuilder.InjectIntoShell`. O `BuildAsync` não recebe nenhum argumento de organização.

Quando `organization.name` está presente e difere de `branding.appName`, lido depois de fundidos o [conjunto de personalização](#branding-sets) e a personalização visual da organização, quando existem (sem distinção entre maiúsculas e minúsculas e
ignorando espaços nas extremidades, para que uma organização com o mesmo nome do inquilino não produza "Acme / A entrar em Acme"), o cartão de início de sessão apresenta um subtítulo sob o título: "A entrar em {name}"
(`data-testid="login-org-name"`, chave i18n `login.signingInTo`). É apresentado uma única vez, pelo cabeçalho partilhado
`AuthLayout`, pelo que todas as rotas montadas através dele (início de sessão, registo, recuperação/reposição da
palavra-passe, as páginas de desafio e de configuração de MFA, a página de dispositivo, o consentimento e o
consentimento de agentes, as concessões e a conta) o mostram de forma idêntica. Nada é apresentado, e o cabeçalho mantém
o espaçamento normal, quando `organization` está ausente, é `null` ou o seu nome coincide com `branding.appName`.

## Personalização visual da organização {#organisation-branding}

Quando o pedido se resolve numa organização, o `BrandingJson` dessa organização é fundido campo a campo sobre a personalização visual que está por baixo: a do inquilino, com o [conjunto de personalização](#branding-sets) do cliente por cima quando a página tem um. O resultado é o membro `branding` do payload de arranque. Um campo nulo ou ausente herda o valor por baixo, as chaves desconhecidas são ignoradas, um valor do tipo errado mantém o valor por baixo para essa chave, `languages` substitui a lista por baixo, e um documento malformado não altera nada. Uma organização não pode definir `showRegistration`. As regras estão em [Organizações](organizations#organization-branding) (`OrganizationBranding.Merge`).

O servidor autónomo constrói o payload de arranque com o `LoginBootPayloadBuilder` para as rotas de início de sessão (`/login`, `/accept-invite` e as restantes rotas da SPA; a raiz `/` é servida como o `index.html` simples, sem payload, pelo que não mostra nenhuma organização), e o `MapAuthagonalLoginFallback()` incorpora-o como `<script type="application/json" id="authagonal-boot">` mesmo antes de `</head>`. O `branding.json` é lido de novo em cada pedido, pelo que uma edição ao ficheiro montado se aplica de imediato; um ficheiro ausente ou malformado é tratado como `{}` (com um aviso se estiver malformado). Se algo falhar, é servido o `index.html` simples e a SPA obtém `/branding.json` como antes.

## Personalização de marca da organização nos e-mails de convite {#organisation-branding-in-invitation-emails}

`Organization.BrandingJson` é um objeto JSON que pertence ao host. Além da página de login ([acima](#organisation-branding)), a biblioteca o lê no e-mail de convite (`IEmailService.SendUserInviteEmailAsync`, veja [Organizações](organizations#inviting-people)). Para um convite a uma organização, o remetente integrado tira dele `appName`, `logoUrl` e `primaryColor`, campo a campo, sobre os padrões do próprio e-mail: `Authagonal`, sem logotipo e `#2563eb` (os padrões do aplicativo de login). Um campo ausente, vazio ou que não seja uma cadeia é tratado como não definido; um logotipo deve ser uma URL `https` absoluta e uma cor, uma cor CSS simples (hexadecimal, `rgb()`/`hsl()` ou palavra-chave); caso contrário também é tratado como não definido. Um JSON malformado é ignorado: um convite nunca é recusado por causa da personalização de marca de uma organização.

O assunto é o título localizado do convite e o nome do aplicativo, o corpo nomeia a organização e cada valor é codificado em HTML. Um convite simples (sem organização) usa os padrões e nomeia o remetente (`Email:SenderName`, senão `Authagonal`).

Um host com o próprio `IEmailService` não é afetado. O `SendUserInviteEmailAsync` padrão da interface envia o e-mail de redefinição de senha com o link de aceitação; sobrescreva-o para enviar um convite com a sua própria marca. A página que o link abre, `/accept-invite`, faz parte do aplicativo de login e usa o `branding.json` do tenant, com a organização que o seu parâmetro `organization` nomeia fundida por cima ([acima](#organisation-branding)). O link integrado não nomeia nenhum cliente, por isso a página não tem [conjunto de personalização](#branding-sets).

## Conjuntos de personalização {#branding-sets}

Um conjunto de personalização é um conjunto com nome de personalização visual das páginas de início de sessão. Um anfitrião define os conjuntos de que precisa, e cada cliente OAuth indica no máximo um. Muitos clientes podem partilhar um conjunto. Quem inicia sessão num cliente que indica um conjunto vê as páginas de início de sessão com ele.

Nenhuma página muda de aspeto até existir um conjunto e um cliente o indicar. Um conjunto não altera nenhum e-mail.

### Definir um conjunto e indicá-lo {#define-a-set-and-name-it}

Um conjunto tem um nome e um documento de personalização com o mesmo formato do `branding.json`. Defina os conjuntos na [configuração](configuration#branding-sets) ou através da [API de administração](admin-api#branding-sets). Um cliente indica o seu conjunto em `BrandingSet` (configuração) ou `brandingSet` (API de administração):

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

Um nome tem de 1 a 64 letras ASCII, dígitos, `-`, `_` e `.`, e começa por uma letra ou um dígito. Os nomes distinguem maiúsculas de minúsculas: `reader` e `Reader` são dois conjuntos. O registo dinâmico de clientes não pode dar um conjunto a um cliente.

### As três camadas {#the-three-layers}

A personalização visual de uma página é construída campo a campo, por esta ordem:

1. a personalização do inquilino (`branding.json`);
2. depois, o conjunto do cliente;
3. depois, a da [organização](#organisation-branding).

Uma camada posterior ganha em cada campo que define. Um campo nulo ou ausente herda. `languages` substitui a lista inteira.

Por exemplo:

| Campo | Inquilino | Conjunto `reader` | Organização | A página mostra |
|---|---|---|---|---|
| `appName` | `Acme Corp` | `Reader` | | `Reader` |
| `primaryColor` | `#1a56db` | `#0f766e` | | `#0f766e` |
| `logoUrl` | `/branding/acme.svg` | `/branding/reader.svg` | `/branding/widgets.svg` | `/branding/widgets.svg` |
| `supportEmail` | `help@acme.com` | | | `help@acme.com` |

A linha "A entrar em {organisation}" segue a sua [regra habitual](#organisation-name), comparada com o `appName` fundido, aqui `Reader`.

### O que um conjunto pode definir {#what-a-set-may-set}

Um conjunto pode definir todos os campos que o `branding.json` pode, os 19 das [Opções](#options):

`appName`, `logoUrl`, `primaryColor`, `supportEmail`, `showForgotPassword`, `showRegistration`, `customCssUrl`, `welcomeTitle`, `welcomeSubtitle`, `languages`, `poweredBy`, `darkMode`, `lightBg`, `lightCardBg`, `darkBg`, `darkCardBg`, `darkPrimaryColor`, `lightLogoBg`, `darkLogoBg`.

Isso inclui `showRegistration`, que uma organização continua a não poder definir. Qualquer outra chave é guardada com o conjunto e não tem efeito. As cores do e-mail estão entre elas.

### Como uma página encontra o seu cliente {#how-a-page-finds-its-client}

Uma página de início de sessão lê o cliente do seu próprio endereço. Usa o primeiro destes que estiver presente:

1. o `client_id` no seu `returnUrl`;
2. o seu próprio parâmetro `client_id` (o início de sessão de um dispositivo);
3. o seu parâmetro `continue_client` (uma ligação de um e-mail).

O primeiro que estiver presente decide. Se esse cliente for desconhecido, estiver desativado ou não indicar nenhum conjunto, a página não tem conjunto e o seguinte não é tentado. A organização é determinada como sem conjuntos.

Um conjunto não é privado: quem conhecer o identificador de um cliente pode abrir uma página de início de sessão com o conjunto dele.

O conjunto chega à página no payload `authagonal-boot`. O servidor autónomo envia-o em todas as rotas de início de sessão exceto a raiz `/`. Um anfitrião que sirva ele próprio a aplicação de início de sessão precisa desse payload, do `LoginBootPayloadBuilder`, para mostrar conjuntos.

### Que páginas mantêm o cliente {#which-pages-keep-the-client}

O cliente do início de sessão acompanha-o em:

- as páginas de início de sessão, registo e palavra-passe esquecida, e as ligações entre elas;
- as páginas de desafio e de configuração de MFA, e a página de consentimento;
- a ligação de reposição da palavra-passe enviada por e-mail. A página de reposição mantém o início de sessão nas suas ligações para iniciar sessão e para pedir de novo;
- os endereços `/login` para onde leva uma ligação de confirmação de e-mail, incluindo os de falha, e a ligação de início de sessão na sua própria página pequena;
- o regresso de um início de sessão externo que tem um `returnUrl`, incluindo o erro de um fornecedor OIDC, como um início de sessão cancelado;
- o `verification_uri_complete` de um dispositivo. Leva `client_id` quando o cliente indica um conjunto, e a página de dispositivo mantém-no durante o início de sessão.

Estas não recebem a personalização do cliente:

- um código de dispositivo escrito em `verification_uri`. Essa pessoa não indicou nenhum cliente, e procurar o código antes do início de sessão permitiria a qualquer um testar códigos;
- uma reposição da palavra-passe pedida, ou uma conta registada, numa página que só tem `continue_client`. A ligação enviada por e-mail (para repor a palavra-passe ou confirmar o endereço) leva um `returnUrl`, e essa página não tem nenhum;
- a página de consentimento de agentes, a menos que o seu `returnUrl` indique um cliente. O identificador no caminho é o do agente, não o da aplicação;
- `/account` e `/grants` abertas sozinhas;
- a pequena página do servidor que uma ligação de confirmação de e-mail abre, que não tem personalização;
- um anfitrião que sirva a aplicação de início de sessão sem o payload de arranque.

### Quando um conjunto não pode ser obtido {#when-a-set-cannot-be-had}

Um conjunto nunca impede uma página. A página é servida com a personalização do inquilino, ou a da organização, quando:

- o cliente é desconhecido ou está desativado, ou não indica nenhum conjunto;
- o cliente indica um conjunto que não existe. O registo tem um aviso que indica o conjunto;
- um armazenamento falha, ou não respondeu em dois segundos. O registo tem um aviso.

Um valor do tipo errado dentro de um conjunto mantém o valor por baixo para esse campo, com um aviso que indica o conjunto.

O armazenamento de conjuntos, `IBrandingSetStore` (`Authagonal.Core.Stores`), é opcional. Os fornecedores Azure, AWS e SQL registam um, e os seus armazenamentos de clientes guardam o nome do conjunto. Um anfitrião com o seu próprio fornecedor que queira conjuntos regista essa interface e guarda `OAuthClient.BrandingSet` no seu armazenamento de clientes. Um anfitrião cujo próprio fornecedor não registe nenhum arranca e serve como antes: as páginas não têm conjunto, as rotas de administração respondem `501` e a secção `BrandingSets` é ignorada com um aviso.

### Anular {#undo-it}

- **Um cliente.** Envie `"brandingSet": ""` ou `null` num `PUT` ao [cliente](admin-api#clients). Na configuração, defina `"BrandingSet": ""`; remover a chave mantém o valor guardado. Uma entrada `Clients` na configuração que indique um conjunto volta a colocá-lo no próximo arranque, por isso altere-a também aí.
- **Um conjunto.** `DELETE /api/v1/branding-sets/{name}`. Os clientes que o indicam mantêm o nome e voltam à personalização do inquilino. Um novo conjunto com esse nome volta a aplicar-se-lhes. Remova-o também da secção `BrandingSets`, ou regressa no próximo arranque.

Uma alteração feita pela API de administração aparece na página seguinte que for servida, sem reiniciar.

## Configuração {#configuration}

Coloque um ficheiro `branding.json` no diretório `wwwroot/` (ou monte-o no contentor Docker):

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

### Opções {#options}

| Propriedade | Tipo | Predefinição | Descrição |
|---|---|---|---|
| `appName` | `string` | `"Authagonal"` | Apresentado no cabeçalho e no título do separador do browser |
| `logoUrl` | `string \| null` | `null` | URL de uma imagem de logótipo. Quando definido, substitui o cabeçalho de texto. |
| `primaryColor` | `string` | `"#2563eb"` | Cor hexadecimal para botões, hiperligações e indicadores de foco |
| `supportEmail` | `string \| null` | `null` | Email de contacto do suporte (reservado para utilização futura) |
| `showForgotPassword` | `boolean` | `true` | Mostra/oculta a hiperligação "Esqueceu a senha?" na página de início de sessão |
| `showRegistration` | `boolean` | `false` | Mostra/oculta a hiperligação de registo self-service |
| `customCssUrl` | `string \| null` | `null` | URL de um ficheiro CSS personalizado carregado depois dos estilos predefinidos |
| `welcomeTitle` | `LocalizedString` | `null` | Saudação opcional apresentada sob o cabeçalho nas páginas de autenticação (string simples ou `{ "en": "...", "de": "..." }`). Nada é apresentado quando não está definida. |
| `welcomeSubtitle` | `LocalizedString` | `null` | Linha opcional sob `welcomeTitle`, no mesmo formato. Nada é apresentado quando não está definida. |
| `languages` | `array \| null` | `null` | Opções do seletor de idioma (`[{ "code": "en", "label": "English" }, ...]`). `null` mostra todos os idiomas incluídos, exceto as localizações de novidade (consulte [Localização](localization)). |
| `poweredBy` | `boolean` | `true` | Mostra/oculta o rodapé "Com tecnologia da Authagonal" nas páginas de autenticação |
| `darkMode` | `"off" \| "auto" \| "force"` | `"auto"` | Tema predefinido quando o visitante ainda não escolheu nenhum: `"off"` (apenas claro), `"auto"` (seguir a preferência do SO), `"force"` (sempre escuro). O seletor de tema do visitante continua a prevalecer. |
| `lightBg` | `string \| null` | `null` | Cor de fundo da página no modo claro |
| `lightCardBg` | `string \| null` | `null` | Cor de fundo do cartão/formulário no modo claro |
| `darkBg` | `string \| null` | `null` | Cor de fundo da página no modo escuro |
| `darkCardBg` | `string \| null` | `null` | Cor de fundo do cartão/formulário no modo escuro |
| `darkPrimaryColor` | `string \| null` | `null` | Substitui `primaryColor` no modo escuro |
| `lightLogoBg` | `string \| null` | `null` | Fundo do chip do logótipo no modo claro (ver abaixo) |
| `darkLogoBg` | `string \| null` | `null` | Fundo do chip do logótipo no modo escuro (ver abaixo) |

Os valores de cor têm de ser uma cor hexadecimal (`#rgb`, `#rrggbb`, `#rrggbbaa`) ou uma expressão `rgb()`/`rgba()`/`hsl()`/`hsla()`; qualquer outro valor é ignorado. As cores por modo são injetadas como uma regra `<style id="branding-theme-vars">` depois dos estilos incluídos: os valores `light*` em `:root:where(:not(.dark))`, para que nunca se apliquem no modo escuro; os valores escuros em `.dark`; e `primaryColor` em `:root`, por ser a cor base de ambos os modos. `:where()` não acrescenta especificidade, pelo que `customCssUrl` continua a sobrepor-se a todas elas.

### Chip de fundo do logótipo {#logo-background-chip}

Se o seu logótipo tiver elementos brancos ou transparentes, pode desaparecer contra o cartão claro. Defina `lightLogoBg` e/ou `darkLogoBg` para apresentar o logótipo dentro de um "chip" arredondado, com margem interior e essa cor de fundo:

```json
{
  "logoUrl": "/branding/logo.svg",
  "lightLogoBg": "#1c1e22",
  "darkLogoBg": "#1c1e22"
}
```

O chip (um wrapper `data-auth="logo-chip"` controlado pela variável CSS `--auth-logo-bg`) só recebe margem interior e fundo quando está configurado um fundo de logótipo, pelo que os inquilinos que não o definem veem o logótipo encostado ao cartão exatamente como antes. Os dois campos são independentes: defina apenas `lightLogoBg` para colocar o logótipo num chip no modo claro e deixá-lo sem chip no modo escuro.

## Exemplo com Docker {#docker-example}

Monte os seus ficheiros de marca no contentor:

```bash
docker run -p 8080:8080 \
  -v ./my-branding/branding.json:/app/wwwroot/branding.json \
  -v ./my-branding/logo.svg:/app/wwwroot/branding/logo.svg \
  -v ./my-branding/custom.css:/app/wwwroot/branding/custom.css \
  -e Storage__ConnectionString="..." \
  -e Issuer="https://auth.example.com" \
  authagonal
```

Ou com docker-compose:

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

A opção `customCssUrl` carrega uma folha de estilos adicional depois dos estilos predefinidos, pelo que as suas regras têm precedência. É útil para mudar tipos de letra, ajustar espaçamentos ou alterar o estilo de elementos específicos. O URL tem de ter a mesma origem (URLs relativos como `/branding/custom.css` são aceites); as folhas de estilos de outra origem são ignoradas silenciosamente.

### Propriedades personalizadas de CSS {#css-custom-properties}

A interface de início de sessão expõe várias propriedades personalizadas de CSS para um controlo detalhado:

| Propriedade | Predefinição | Descrição |
|---|---|---|
| `--brand-primary` | `#2563eb` | Cor principal para botões, hiperligações e anéis de foco |
| `--auth-bg` | `#f3f4f6` | Cor de fundo da página |
| `--auth-card-bg` | `#ffffff` | Cor de fundo do cartão/formulário |
| `--auth-logo-bg` | `transparent` | Fundo do chip do logótipo (a margem interior do chip só aparece quando está configurado um fundo de logótipo) |
| `--auth-radius` | `0.5rem` | Raio dos cantos do cartão de autenticação |
| `--auth-font` | *(herdado; pilha de tipos de letra do sistema)* | Família de tipo de letra do cartão de autenticação |
| `--auth-heading` | `#111827` | Cor do texto dos títulos |

As variáveis de cor aqui indicadas correspondem diretamente a campos de configuração (`primaryColor`, `lightBg`/`darkBg`, `lightCardBg`/`darkCardBg`, `lightLogoBg`/`darkLogoBg`), pelo que deve preferir a configuração para alterações simples de cor e reservar o CSS personalizado para tudo o resto.

Substitua-as no seu CSS personalizado:

```css
:root {
  --brand-primary: #059669;
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

A interface de início de sessão usa Tailwind CSS. O CSS personalizado pode visar elementos HTML padrão e classes utilitárias do Tailwind. Os componentes de interface exportados (`Button`, `Input`, `Card`, `Alert`, etc.) usam Tailwind internamente.

## Modo escuro {#dark-mode}

A SPA de início de sessão inclui os temas claro, escuro e **sistema**. O seletor de tema está sempre visível no layout. A escolha do utilizador é guardada em `localStorage` sob a chave `auth-theme`.

### Como funciona {#how-it-works-1}

- **Predefinição**: até o visitante escolher um tema, a opção de marca `darkMode` define a predefinição: `"off"` (claro), `"auto"` (sistema, a predefinição) ou `"force"` (escuro). Assim que o visitante usa o seletor, a sua escolha prevalece sempre.
- **Deteção**: quando o tema é "sistema", a SPA observa `window.matchMedia('(prefers-color-scheme: dark)')` e volta a aplicar o tema automaticamente à medida que a preferência do SO muda.
- **Aplicação**: a SPA alterna uma classe `.dark` em `<html>`. A variante dark do Tailwind (`&:where(.dark, .dark *)`) ativa os estilos escuros compilados em todos os componentes.
- **Persistência**: as escolhas explícitas "claro" / "escuro" / "sistema" são guardadas em `localStorage`.

### Variáveis CSS {#css-variables}

Os valores claros são declarados em `:root`; as substituições do modo escuro estão limitadas a `.dark`, pelo que a marca do inquilino em `customCssUrl` tem sempre precedência quando é fornecida.

| Variável | Claro | Escuro |
|---|---|---|
| `--auth-bg` | `#f3f4f6` (ou `lightBg`) | `#030712` (ou `darkBg`) |
| `--auth-card-bg` | `#ffffff` (ou `lightCardBg`) | `#111827` (ou `darkCardBg`) |
| `--auth-heading` | `#111827` | `#f9fafb` |
| `--auth-logo-bg` | `transparent` (ou `lightLogoBg`) | `transparent` (ou `darkLogoBg`) |
| `--brand-primary` | `#2563eb` (ou `primaryColor`) | o valor claro (ou `darkPrimaryColor`) |

### Desativar ou substituir {#disabling-or-overriding}

A marca do inquilino prevalece sempre. Para impor um único tema, defina os seus próprios valores em `customCssUrl`:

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

Para remover completamente o seletor de tema, use a via do pacote npm, importe `AuthLayout` e apresente-o sem o seletor, ou faça um fork da SPA.

### Atributos de dados {#data-attributes}

Todos os elementos do formulário de início de sessão têm atributos `data-auth` para seleção por CSS e automatização de testes:

| Atributo | Elemento |
|---|---|
| `data-auth="page"` | Wrapper principal da página |
| `data-auth="header"` | Secção do cabeçalho |
| `data-auth="logo-chip"` | Wrapper em torno da imagem do logótipo (só tem margem interior quando está definido um fundo de logótipo) |
| `data-auth="logo"` | Imagem do logótipo |
| `data-auth="app-name"` | Título com o nome da aplicação |
| `data-auth="welcome-title"` / `data-auth="welcome-subtitle"` | As linhas opcionais `welcomeTitle` / `welcomeSubtitle` (só presentes quando definidas) |
| `data-auth="content"` | Área de conteúdo principal |
| `data-auth="languages"` | Seletor de idioma |
| `data-auth="language-trigger"` | Botão que abre o seletor de idioma |
| `data-auth="theme-toggle"` | Seletor de tema claro/sistema/escuro |
| `data-auth="powered-by"` | Rodapé "Com tecnologia da Authagonal" |
| `data-auth="login-form"`, `"email-field"`, `"password-field"`, `"submit-button"` | O formulário de início de sessão e as suas partes (apenas na página de início de sessão) |

Vise-os no seu CSS personalizado:

```css
[data-auth="header"] {
  background: linear-gradient(135deg, #667eea, #764ba2);
}
```

### Exemplo: fundo e tipo de letra personalizados {#example-custom-background-and-font}

```css
/* custom.css */
body {
  font-family: 'Inter', sans-serif;
  background-color: #0f172a;
}
```

## Níveis de personalização {#customization-tiers}

| Nível | O que faz | Via de atualização |
|---|---|---|
| **Apenas configuração** | Montar `branding.json` + logótipo | Sem atritos: atualize a imagem Docker e mantenha as suas montagens |
| **Configuração + CSS** | Acrescentar `customCssUrl` com substituições de estilo | Igual; as classes CSS são estáveis |
| **Pacote npm** | `npm install @authagonal/login`, personalizar `branding.json`, compilar para `wwwroot/` | Atualizável: `npm update` obtém as novas versões |
| **Fork da SPA** | Clonar `login-app/`, modificar o código-fonte, compilar a sua própria versão | A interface é sua; as atualizações do servidor são independentes |
| **Escrever a sua própria** | Construir um frontend totalmente personalizado sobre a API de autenticação | Controlo total; consulte [API de autenticação](auth-api) para o contrato |

Consulte `demos/custom-server/` para um exemplo funcional com marca personalizada (tema verde, "Acme Corp").

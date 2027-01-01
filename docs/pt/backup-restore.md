---
layout: default
title: Cópia de segurança e restauro
locale: pt
---

# Cópia de segurança e restauro

A Authagonal disponibiliza duas ferramentas CLI para fazer cópias de segurança e restaurar dados do Azure Table Storage. Ambas são aplicações de consola .NET no diretório `tools/`, e ambas são invólucros finos sobre o pacote NuGet `Authagonal.Backup`. Os anfitriões que precisem de cópias de segurança agendadas, multi-inquilino ou fora do sistema de ficheiros podem utilizar a biblioteca diretamente (consulte [Utilizar a biblioteca](#using-the-library)).

## Cópia de segurança {#backup}

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### Opções {#options}

| Opção | Descrição |
|---|---|
| `--connection-string <conn>` | Cadeia de ligação do Azure Table Storage (ou defina a variável de ambiente `STORAGE_CONNECTION_STRING`) |
| `--output <dir>` | Diretório de saída (predefinição: `./backups`) |
| `--incremental` | Copiar apenas as entidades alteradas desde a última cópia de segurança |
| `--tables <t1,t2,...>` | Lista de tabelas separadas por vírgulas (predefinição: todas as tabelas da Authagonal) |
| `--prefix <prefix>` | Prefixo dos nomes das tabelas (para armazenamento multi-inquilino) |
| `--gzip` | Comprimir os ficheiros da cópia de segurança com gzip (`.jsonl.gz`) |
| `--encryption-key <base64>` | Chave de encriptação de chaves AES-256 de 32 bytes. Encripta todos os ficheiros de dados e o ficheiro `_tombstones`. Mantenha-a **fora** do destino da cópia de segurança. Também lê `BACKUP_ENCRYPTION_KEY` (prefira esta opção; ver abaixo). |
| `--manifest-key <base64>` | Chave HMAC de ≥32 bytes. Assina o manifesto para que o restauro possa provar que os hashes registados não foram reescritos juntamente com os ficheiros. Mantenha-a **fora** do destino da cópia de segurança. Também lê `BACKUP_MANIFEST_KEY` (prefira esta opção; ver abaixo). |
| `--dry-run` | Mostrar o que seria copiado sem escrever nada |

Ambas as ferramentas verificam toda a linha de comandos antes de se ligarem a seja o que for. Um argumento que não conheçam, uma opção sem o seu valor ou um valor que não consigam ler (um interruptor a que se dê algo diferente de `true` ou `false`, um `--mode` desconhecido) é comunicado e a ferramenta sai com `1`. Um interruptor sozinho significa `true`, `--DryRun` é o mesmo que `--dry-run`, os nomes e os valores de interruptores e modos ignoram maiúsculas e minúsculas, `--name=value` funciona tal como `--name value`, e `--help` lista as opções.

### Formato de saída {#output-format}

Cada cópia de segurança cria um diretório com carimbo temporal:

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

Com `--prefix`, as cópias de segurança ficam aninhadas um nível mais abaixo, sob o prefixo: `backups/acmecorp/20260329-120000/`.
É isto que impede que as cópias de segurança completas de dois inquilinos que caiam no mesmo diretório `--output` no mesmo
segundo colidam. O id da cópia de segurança continua a ser apenas um carimbo temporal `yyyyMMdd-HHmmss[-incr]` com
resolução de um segundo e sem prefixo, pelo que, sem o aninhamento, dois prefixos copiados no mesmo
segundo receberiam o mesmo id e, portanto, o mesmo diretório. Aponte `--input` para o
diretório aninhado para restaurar a partir dele (`--input backups/acmecorp/20260329-120000`); as execuções sem prefixo
não são afetadas e mantêm a estrutura plana mostrada acima.

Cada ficheiro `.jsonl` contém um objeto JSON por linha (um por entidade da tabela). Com `--gzip`, os ficheiros são comprimidos como `.jsonl.gz`. O `_manifest.json` regista o id da cópia de segurança, o carimbo temporal, o modo (`full` ou `incremental`), a compressão, a marca de água incremental, as contagens de entidades por tabela, a contagem de tombstones, quais as tabelas (se as houver) lidas através do registo de alterações (`ChangeLogTables`; null significa cobertura por varredura completa) e os hashes SHA-256 dos ficheiros para verificação de integridade.

As cópias de segurança incrementais também escrevem um ficheiro `_tombstones.jsonl(.gz)` que regista as eliminações desde a marca de água: uma linha por linha eliminada, com `Table`, `PartitionKey`, `RowKey` e `DeletedAt`. O restauro reproduz-nas para que as linhas eliminadas não ressuscitem (consulte [Reprodução de tombstones](#tombstone-replay)).

Os valores das entidades fazem o percurso de ida e volta com exatidão: cada linha copiada transporta um marcador de formato `"@v"` e uma anotação explícita `"{column}@odata.type"` (`Edm.Guid`, `Edm.DateTime`, `Edm.Binary`, `Edm.Int64`, `Edm.Double`) para cada coluna que o JSON não consiga representar sem ambiguidade, pelo que o restauro grava os tipos originais em vez de valores convertidos em cadeia ou novamente inferidos.

### Verificação de integridade {#integrity-verification}

Cada manifesto de cópia de segurança inclui um dicionário `FileHashes` que associa os nomes dos ficheiros aos respetivos hashes SHA-256. O restauro verifica a cópia de segurança inteira antes de alterar seja o que for: cada ficheiro abrangido, incluindo o ficheiro de tombstones, é copiado para um ficheiro temporário, verificado contra o seu hash registado, decifrado, descomprimido e analisado linha a linha, e as linhas são depois escritas a partir dessas mesmas cópias, pelo que os bytes verificados são os bytes que são gravados. Um ficheiro que falhe qualquer um destes passos, um ficheiro de dados ausente do manifesto ou um ficheiro listado no manifesto que falte no armazenamento fazem o restauro ser recusado com o destino intacto, e a mensagem indica o nome do ficheiro. `--dry-run` executa as mesmas verificações. As cópias de segurança escritas antes de existir o hashing de integridade (sem `FileHashes`) não podem ser verificadas e são recusadas, a menos que se utilize `--allow-unverified`. Uma cópia de segurança que não capturou nada (todas as tabelas e a contagem de tombstones a zero) não escreve nenhum ficheiro e, por isso, não tem hash; é restaurada sem essa opção, e um ficheiro encontrado nela é recusado como não listado. Um id de cópia de segurança sem manifesto e sem ficheiros é recusado como não encontrado, quaisquer que sejam as opções definidas. Uma cópia de segurança cujo manifesto regista linhas para uma tabela abrangida que não tem ficheiro de dados é recusada em todos os modos de restauro, com a verificação ligada ou desligada; `--tables` permite restaurar as outras tabelas, a menos que o manifesto registe também um hash para o ficheiro em falta, o que recusa o restauro inteiro enquanto a verificação estiver ligada. A fusão e a consolidação também recusam uma entrada assim, e ainda uma cujo ficheiro de dados de uma tabela registada com linhas não contém nenhuma. Uma cópia de segurança cujo manifesto regista eliminações e que não contém ficheiro de tombstones é recusada nos mesmos casos, já que, de outro modo, as linhas eliminadas permaneceriam; `--tables` não levanta esta recusa. `RestoreOptions.ApplyTombstones = false` restaura as suas linhas sem as eliminações (`Authagonal.Restore` não tem opção para isso), a menos que o manifesto registe um hash para o ficheiro em falta e a verificação esteja ligada. A verificação pode ser desativada programaticamente através de `RestoreOptions.VerifyIntegrity` (predefinição `true`); os ficheiros continuam a ser todos lidos e analisados antes de qualquer alteração.

Antes de a primeira tabela ser tocada, cada nome de tabela que o restauro escreveria, `--prefix` incluído, é verificado contra as regras do Azure (de 3 a 63 letras e dígitos, sem começar por um dígito, e diferente de `tables`), também num dry run.

As tabelas são depois aplicadas uma de cada vez, pela ordem do conjunto de tabelas (`Users` primeiro), e as eliminações de cada tabela depois das suas linhas. Se o serviço de armazenamento falhar a meio, o erro indica as tabelas concluídas, a que está em curso e as que não foram iniciadas; execute o restauro de novo depois de a causa estar corrigida. Uma única linha que o serviço rejeite (uma resposta 4xx) é contada como erro e o restauro prossegue. Um dry run não consegue prever uma rejeição, pelo que as suas contagens podem diferir das da execução real: conta a linha como restaurada e, se a linha foi eliminada e depois recriada, deixa de fora a eliminação, que a execução real aplica quando a linha nova é rejeitada. O diretório temporário (`TMPDIR`) precisa de espaço para todos os ficheiros abrangidos em simultâneo, no tamanho em que estão armazenados. As cópias contêm o que o arquivo contém (texto cifrado, no caso de uma cópia de segurança encriptada), são removidas quando o restauro termina e, em Linux e macOS mas não em Windows, são criadas legíveis apenas pelo seu proprietário; em Linux e macOS não têm nome no disco enquanto estão abertas, pelo que um processo morto não deixa nenhuma para trás.

### Passe as chaves por variável de ambiente, não na linha de comandos {#pass-the-keys-by-environment-variable-not-on-the-command-line}

Ambas as ferramentas leem `BACKUP_ENCRYPTION_KEY` e `BACKUP_MANIFEST_KEY`, e uma cópia de segurança agendada deve utilizá-las.

Uma flag passa a fazer parte da linha de comandos do processo. No Kubernetes, isso significa que a especificação do CronJob contém literalmente a
KEK em base64 e a chave HMAC, pelo que qualquer pessoa com `get`/`list` sobre cronjobs ou pods nesse namespace consegue ler ambas
com `kubectl get cronjob -o yaml`, um conjunto de principais muito mais amplo do que os detentores do Secret, e um conjunto
habitualmente concedido a dashboards só de leitura e a contas de serviço de CI. Os mesmos valores são visíveis em
`/proc/<pid>/cmdline` para qualquer processo no nó, e em qualquer histórico de shell ou registo de CI que tenha montado o
comando. `--connection-string` tem um caminho por variável de ambiente exatamente por esta razão; as duas chaves que protegem
o arquivo não tinham.

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

Uma flag continua a prevalecer se ambas estiverem definidas, pelo que um restauro interativo pontual não precisa de nenhuma alteração.

Os hashes estabelecem que o arquivo corresponde ao manifesto, não que algum dos dois seja autêntico: o manifesto está no mesmo destino que os dados, pelo que quem conseguir reescrever `Clients.jsonl.gz` consegue reescrever a linha que regista o seu hash. `--manifest-key` resolve isso: a cópia de segurança calcula o HMAC do manifesto, o restauro verifica-o, e a chave reside num local a que quem escreve a cópia de segurança não consegue chegar. **O restauro falha de forma fechada**: sem `--manifest-key`, recusa em vez de emitir um aviso, e `--allow-unauthenticated-manifest` é a exclusão explícita para arquivos escritos antes da assinatura de manifestos.

Um manifesto regista `TablePrefix`, `Source` e `RequestedTables`, e a sua assinatura abrange-os. Uma versão que não conheça estas propriedades não consegue autenticar um manifesto assinado que contenha qualquer uma delas: atualize o que restaura ou funde com uma chave de manifesto antes do que faz as cópias, ou ao mesmo tempo. Os manifestos assinados por versões anteriores continuam a ser verificados.

### Cópias de segurança incrementais {#incremental-backups}

Passe `--incremental` para copiar apenas as entidades modificadas desde a última cópia de segurança bem-sucedida. A ferramenta utiliza a propriedade `Timestamp` integrada do Azure Table Storage para filtrar e acompanha a marca de água máxima num ficheiro `.lastbackup` no diretório de saída.

Se não existir nenhum ficheiro `.lastbackup`, a primeira execução incremental faz uma cópia de segurança completa.

Cada filtro incremental por `Timestamp` subtrai uma pequena margem de segurança (`BackupDefaults.WatermarkSkewMargin`, 5 minutos) antes de filtrar. A marca de água vem do relógio de quem chama, enquanto os carimbos temporais das linhas são atribuídos pelo serviço de armazenamento, pelo que uma mutação confirmada dentro do desvio de relógio seria, de outro modo, perdida por esta execução e por todas as seguintes. Reler a margem custa algumas linhas duplicadas por execução, que a semântica de upsert do restauro elimina.

### Tabelas predefinidas {#default-tables}

A ferramenta de cópia de segurança inclui por predefinição todas as tabelas da Authagonal (`BackupDefaults.Tables`):

`Users`, `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `Clients`, `Grants`, `GrantsBySubject`, `GrantsByExpiry`, `SigningKeys`, `SsoDomains`, `SamlProviders`, `OidcProviders`, `UpstreamRefreshTokens`, `UserProvisions`, `OwedCompensations`, `MfaCredentials`, `MfaChallenges`, `MfaWebAuthnIndex`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`, `ScimGroupRoleMappings`, `Roles`, `UserRoles`, `Scopes`, `BrandingSets`, `AgentProfiles`, `ProvisioningApps`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships`, `OrganizationEvents`

`OwedCompensations` guarda as eliminações de compensação que uma transação de [aprovisionamento](provisioning#compensating-deletes-and-owed-deletes) falhada ainda deve a uma aplicação a jusante.

`AgentProfiles`, `UserRoles` e `UpstreamRefreshTokens` estão no conjunto deliberadamente: sem elas, uma implementação restaurada fica, sem que se note, mais fraca do que a que foi copiada (os clientes de agente perdem o seu limite máximo e as verificações de consentimento, as funções estão definidas mas ninguém as detém, os tokens de atualização a montante desaparecem).

As tabelas transitórias (`SamlReplayCache`, `OidcStateStore`, `RevokedTokens`) são excluídas por predefinição, uma vez que as suas entradas estão limitadas pelos tempos de vida dos tokens; inclua-as explicitamente com `--tables`, se necessário. A tabela de registo de alterações `Tombstones` é tratada separadamente pelo motor de cópia de segurança e não deve ser listada.

### As chaves de assinatura são excluídas por predefinição {#signing-keys-are-excluded-by-default}

A tabela `SigningKeys` está na lista de tabelas predefinida, mas é **filtrada das cópias de segurança por predefinição** (`BackupOptions.IncludeSigningKeys`, predefinição `false`; a CLI nunca a ativa). Nos anfitriões que utilizam a origem de chaves local (guardada em tabela), esta tabela contém a **chave privada** de assinatura de JWT, e gravá-la num ficheiro de cópia de segurança em texto simples permitiria a qualquer pessoa que leia a cópia de segurança forjar tokens. Isto aplica-se a **todos** os anfitriões: a assinatura de JWT não é delegada no Vault Transit, pelo que não existe nenhuma configuração em que a tabela `SigningKeys` não contenha uma chave privada.

> ⚠️ Só opte pela inclusão através de `BackupOptions.IncludeSigningKeys` quando o próprio destino da cópia de segurança estiver encriptado em repouso e com acesso controlado. O mesmo se aplica ao resto da cópia de segurança: com o fornecedor de segredos predefinido de **texto simples**, as cópias de segurança também contêm em claro os segredos de cliente OIDC a montante e as sementes TOTP / MFA. Consulte [Configuração → Fornecedor de segredos](configuration#secret-provider).

### `--tables` indica tabelas do conjunto de cópia de segurança
{: id="--tables-names-tables-from-the-backup-set"}

Só podem ser indicadas tabelas do conjunto de tabelas declarado (`BackupDefaults.Tables`, ou `KnownTables` abaixo). Uma tabela fora dele é recusada logo à partida, em vez de
produzir um arquivo que o restauro rejeitaria. A lista de permissões do restauro é esse mesmo conjunto, pelo que um arquivo que indicasse
qualquer outra tabela poderia ser escrito, ter o hash calculado e ser assinado, e depois nunca ser restaurado. As tabelas transitórias (entradas
de tokens revogados, contadores de limitação de taxa) são excluídas deliberadamente: expiram por si mesmas, e restaurar linhas desatualizadas
não serve para nada.

## Restauro {#restore}

**Desative os registos enquanto restaura para uma implementação em funcionamento.** O índice de emails e os perfis de utilizador são restaurados a partir de tabelas separadas. Um novo utilizador cujo endereço está indexado a um utilizador sem perfil fica com o endereço, pelo que um endereço cujo utilizador ainda não foi restaurado pode ser registado. Bloqueie `POST /api/auth/register` à frente do servidor até o restauro terminar, e suspenda as outras vias que criam utilizadores (aprovisionamento SCIM, primeiro início de sessão através de um fornecedor de identidade, a API de administração).

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### Opções {#options-1}

| Opção | Descrição |
|---|---|
| `--connection-string <conn>` | Cadeia de ligação do Azure Table Storage (ou defina a variável de ambiente `STORAGE_CONNECTION_STRING`) |
| `--input <dir>` | Diretório da cópia de segurança a partir do qual restaurar |
| `--mode <mode>` | Modo de restauro: `upsert` (predefinição), `merge` ou `clean` |
| `--tables <t1,t2,...>` | Lista de tabelas a restaurar, separadas por vírgulas (predefinição: todos os ficheiros `.jsonl`/`.jsonl.gz` da cópia de segurança) |
| `--prefix <prefix>` | Prefixo dos nomes das tabelas (para armazenamento multi-inquilino) |
| `--clean-env <env>` | Com `--mode clean`, apagar apenas as linhas deste ambiente (prefixo de PartitionKey `<env>|`) |
| `--allow-clean-from-incremental` | Permitir `--mode clean` a partir de uma cópia de segurança incremental |
| `--allow-clean-all-envs` | Permitir `--mode clean` sem `--clean-env`, esvaziando a tabela inteira |
| `--encryption-key <base64>` | A chave de encriptação de chaves de 32 bytes com que a cópia de segurança foi escrita. Obrigatória para um arquivo encriptado. Também lê `BACKUP_ENCRYPTION_KEY`. |
| `--manifest-key <base64>` | A chave HMAC com que a cópia de segurança foi assinada. **Obrigatória**, a menos que se utilize `--allow-unauthenticated-manifest`. Também lê `BACKUP_MANIFEST_KEY`. |
| `--allow-unauthenticated-manifest` | Restaurar sem `--manifest-key`, aceitando hashes que detetam corrupção mas não adulteração |
| `--allow-unencrypted` | Com `--encryption-key`, aceitar uma cópia de segurança que não esteja encriptada, ou o ficheiro `_tombstones` em texto simples de uma cópia de segurança encriptada mais antiga restaurada sem `--manifest-key` (consulte [Reprodução de tombstones](#tombstone-replay)). Nunca aceita um ficheiro de dados em texto simples numa cópia de segurança encriptada |
| `--allow-unverified` | Restaurar uma cópia de segurança cujo manifesto não contenha nenhum hash de ficheiro |
| `--dry-run` | Mostrar o que seria restaurado e limpo sem escrever nem eliminar |

### Modos de restauro {#restore-modes}

| Modo | Comportamento |
|---|---|
| `upsert` | Inserir ou substituir cada entidade. Os dados existentes são substituídos. |
| `merge` | Inserir ou fundir. As propriedades existentes que não estejam na cópia de segurança são preservadas, exceto numa linha que a cópia de segurança regista como eliminada e depois recriada, que é substituída por inteiro: uma coluna que exista apenas no destino perde-se. |
| `clean` | Eliminar todos os dados existentes em cada tabela que a cópia de segurança capturou e depois restaurar. |

Os ficheiros de cópia de segurança comprimidos com gzip (`.jsonl.gz`) são detetados e descomprimidos automaticamente; não são necessárias flags adicionais.

Um restauro também faz recuar as versões dos [eventos de organização](organizations#organization-events) juntamente com os restantes dados, pelo que cada consumidor desses eventos tem de descartar as suas marcas de versão aplicada e [voltar a ler o estado atual](organizations#applying-events-in-a-consumer) antes de aplicar mais.

Um restauro limpo limpa todas as tabelas que o manifesto lista, incluindo uma que estivesse vazia no momento da cópia e que, por isso, não tem ficheiro de dados, e todas as tabelas para as quais a cópia de segurança contém um ficheiro de dados; `--tables` limita quais. `SigningKeys` não é tocada, a menos que `RestoreOptions.IncludeSigningKeys` esteja definido. Uma tabela que o manifesto não lista e para a qual a cópia de segurança não contém ficheiro de dados não é tocada: uma acrescentada por uma versão mais recente, uma deixada fora da cópia com `--tables` ou uma que não existia quando a cópia foi feita. O mesmo acontece, com um aviso, a uma tabela listada que esteja fora do conjunto de tabelas deste restauro (`KnownTables`) e não tenha ficheiro de dados; uma que tenha um ficheiro de dados faz recusar o restauro inteiro, e `--tables` não levanta essa recusa. Restaurar uma incremental com `--allow-clean-from-incremental` limpa apenas as tabelas para as quais ela tem dados. As tabelas limpas são impressas (`RestoreResult.CleanedTables`) e, com `--dry-run`, são impressas como `Would clean` e nada é tocado.

### Reprodução de tombstones {#tombstone-replay}

O restauro aplica o ficheiro `_tombstones` da cópia de segurança, as eliminações de cada tabela depois das suas linhas: cada chave registada é eliminada das tabelas restauradas (`RestoreOptions.ApplyTombstones`, predefinição `true`). As eliminações de uma incremental fazem tanto parte do seu estado como os seus upserts; ignorá-las ressuscitaria linhas eliminadas, incluindo as apagadas ao abrigo do RGPD, ao restaurar uma sequência de completa mais incrementais. Uma chave que foi eliminada e depois recriada antes da cópia de segurança está tanto nos ficheiros de dados como no ficheiro de tombstones; o restauro mantém-na, pela mesma regra de carimbo temporal que uma consolidação aplica (consulte [Consolidações](#rollups)). A regra compara o carimbo temporal da linha tal como registado nos ficheiros de dados dessa cópia, pelo que precisa que a tabela da chave esteja na cópia de segurança. A maioria dos armazenamentos regista uma eliminação no log imediatamente antes de a executar. Uma linha atualizada entre as duas, e lida pela cópia de segurança antes de ser eliminada, tem um carimbo temporal posterior ao da eliminação, pelo que conta como recriada e é restaurada embora a origem já não a tenha. Restaurar a incremental seguinte normalmente remove-a. Pode não o fazer quando o armazenamento também regista as suas escritas no log (consulte [Incrementais orientadas pelo registo de alterações](#change-log-driven-incrementals)), porque a entrada da atualização pode substituir a da eliminação no registo de alterações; e uma consolidação da cadeia mantém a linha até à próxima cópia de segurança completa. O restauro mantém as chaves eliminadas em memória enquanto é executado, cerca de 220 MB por cada milhão delas. As cópias de segurança completas não têm ficheiro de tombstones. Ao restaurar uma cópia de segurança completa seguida de incrementais, aplique-as da mais antiga para a mais recente, para que uma recriação posterior fique depois de uma eliminação anterior. O hash do ficheiro de tombstones é verificado contra o manifesto, tal como os ficheiros de dados, e numa cópia de segurança encriptada é encriptado como eles.

As versões anteriores escreviam em texto simples o ficheiro de tombstones de uma incremental cifrada. Um ficheiro assim é aceite quando corresponde ao hash no manifesto e o manifesto está autenticado (`ManifestKey` fornecida e o seu MAC verificado), e é comunicado como aviso (`RestoreOptions.OnWarning`, `MergeService.OnWarning`, `RollupService.OnWarning`; a saída de erro padrão se não forem definidos). Sem um manifesto autenticado, o hash nada prova, pois quem puder escrever no destino das cópias pode reescrever ambos. O restauro recusa então antes de alterar seja o que for, a menos que `RestoreOptions.AllowUnencrypted` (`--allow-unencrypted`) esteja definido, caso em que aplica o ficheiro com um aviso. Essa opção também aceita uma cópia que não está de todo cifrada, por isso defina-a apenas para uma cópia que saiba ser antiga. O `AllowUnencrypted` de uma fusão ou consolidação serve apenas para uma entrada que não está de todo cifrada, não para este ficheiro: forneça a chave do manifesto ou faça uma nova cópia completa. Um ficheiro de dados numa cópia cifrada nunca é aceite em texto simples.

### Ida e volta exata dos tipos {#exact-type-round-trip}

As linhas escritas com o marcador de formato `"@v"` transportam anotações de tipo EDM explícitas, pelo que o restauro reconstrói exatamente os tipos de coluna originais (`Int64`, `Guid`, `Binary`, `DateTime`, `Double`); uma cadeia sem anotação é restaurada como cadeia. Os ficheiros de cópia de segurança antigos sem o marcador recorrem à inferência baseada na forma, mantida apenas para que as cópias de segurança antigas continuem restauráveis (a inferência pode atribuir o tipo errado a colunas de cadeia com forma de GUID ou de data).

### Códigos de saída {#exit-codes}

| Código | Significado |
|---|---|
| `0` | Sucesso |
| `1` | Erro (argumentos em falta, entrada inválida) |
| `2` | Sucesso parcial (algumas entidades tiveram erros) |

### Um anfitrião com as suas próprias tabelas: `KnownTables` {#a-host-with-its-own-tables-knowntables}

`BackupOptions.KnownTables` e `RestoreOptions.KnownTables` (ambos `string[]?`; null significa `BackupDefaults.Tables`) declaram o conjunto de tabelas que um arquivo da sua implementação pode legitimamente indicar. Um anfitrião que guarde os seus próprios dados ao lado dos da Authagonal e copie os dois como um único arquivo define-o; caso contrário, todas as cópias de segurança que indiquem essas tabelas são recusadas logo à partida (`BackupService.cs:48`) e todos os restauros recusam o arquivo (`RestoreService.cs:17,167`).

- O anfitrião declara o conjunto antecipadamente. Nunca é derivado do arquivo, e é precisamente essa a questão: não é o arquivo que escolhe as tabelas em que um restauro escreve.
- Passe o **mesmo** conjunto a ambas as opções. Uma cópia de segurança feita com um conjunto mais amplo só é restaurada por um restauro que declare esse mesmo conjunto.

### Restaurar uma cópia completa e as suas incrementais {#restoring-a-full-backup-and-its-incrementals}

Uma execução de restauro trata uma só cópia de segurança. A ordem de execuções separadas é da sua responsabilidade: primeiro a completa e depois cada incremental posterior, da mais antiga para a mais recente. Um restauro não consegue saber que uma execução ficou de fora, foi repetida ou foi feita fora de ordem, e nada consegue saber que falta a última incremental. Para que uma cadeia seja verificada, funda-a primeiro e restaure a cópia fundida (ver [O que uma fusão verifica](#what-a-merge-checks)). Um restauro avisa, porém (`RestoreOptions.OnWarning`; a saída de erro padrão se não for definido), quando o manifesto indica um id diferente daquele com que foi lido, como num diretório de cópia duplicado ou com o nome alterado, e não a recusa por isso. A ferramenta de restauro obtém o id da última parte de `--input`, pelo que uma ligação como `latest`, ou um volume montado com outro nome, produz esse aviso para uma cópia perfeitamente boa.

## Utilizar a biblioteca {#using-the-library}

O pacote NuGet `Authagonal.Backup` expõe as mesmas operações de forma programática, para serviços em segundo plano ou orquestração personalizada:

| Tipo | Finalidade |
|---|---|
| `BackupService` | Executa uma cópia de segurança completa ou incremental sobre um `TableServiceClient`, escrevendo para um `IBackupTarget` |
| `RestoreService` | Verifica os hashes e grava uma cópia de segurança de volta no Table Storage |
| `MergeService` | Transmite uma cópia de segurança completa mais as incrementais (e os respetivos tombstones) para uma única vista do estado atual |
| `RollupService` | Consolida as incrementais numa nova cópia de segurança completa, eliminando opcionalmente as cópias de origem |
| `BackupOptions` / `RestoreOptions` | Configuração por execução |
| `BackupDefaults` | Lista de tabelas predefinida e predefinições do registo de alterações |
| `IBackupSource` / `IBackupTarget` | Abstrações de armazenamento; `FileSystemBackupSource` / `FileSystemBackupTarget` são as implementações integradas. Implemente `IBackupTarget` para escrever para armazenamento de blobs ou outro destino. |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### Incrementais orientadas pelo registo de alterações {#change-log-driven-incrementals}

O Azure Table Storage só indexa `PartitionKey` e `RowKey`, pelo que uma cópia de segurança incremental filtrada por `Timestamp` continua a ser uma varredura completa de cada tabela. Para o evitar, os armazenamentos da Authagonal registam cada mutação num registo de alterações através do ponto de extensão `IChangeWriter` (`Authagonal.Core`), implementado para o Azure por `TableChangeWriter` (`Authagonal.AzureProvider`). É uma única tabela física, ainda com o nome `Tombstones`: PK = o nome lógico da tabela, RK = `"{pk}|{rk}"`, uma coluna `Op` com `"U"` (upsert) ou `"D"` (eliminação), e colunas `OrigPK`/`OrigRK` autoritativas (um `|` dentro da PartitionKey original torna ambígua a divisão da RowKey composta, pelo que o leitor da cópia de segurança confia nas colunas e só recorre à divisão para linhas antigas). Cada chave tem uma única linha (upsert com substituição), pelo que a última operação numa janela de cópia de segurança prevalece.

Com o caminho do registo de alterações ativado, uma cópia de segurança incremental enumera as entradas `Op = "U"` do registo de alterações de uma tabela desde a marca de água e faz uma leitura pontual de cada linha ativa, em vez de varrer a tabela. A funcionalidade é **opcional e está desativada por predefinição**: `BackupOptions.ChangeLoggedTables` nulo ou vazio significa que todas as tabelas permanecem no caminho de varredura, pelo que o mecanismo é distribuído inerte até uma ativação deliberada (uma implementação não pode perder, sem aviso, linhas alteradas por código anterior à captura). Duas predefinições:

| Predefinição | Conteúdo |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | As tabelas cujas escritas são totalmente capturadas pelo registo de alterações: `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `ScimGroupRoleMappings`, `ProvisioningApps`, `OwedCompensations`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | O mesmo conjunto mais `Users`. As escritas de estado de início de sessão de Users não são deliberadamente capturadas (caminho crítico, pouco valor), pelo que esta predefinição **só é segura quando também executa a varredura completa de salvaguarda descrita abaixo** |

A propriedade `ChangeLogTables` do manifesto lista as tabelas que uma execução leu através do registo de alterações; nulo ou vazio significa que a execução teve cobertura por varredura completa (uma cópia de segurança completa, uma incremental simples por varredura ou uma varredura de salvaguarda).

### Varredura completa de salvaguarda {#full-scan-backstop}

Como a captura do registo de alterações pode perder escritas (campos de estado de início de sessão, escritores fora dos armazenamentos, pods a executar código anterior à captura durante uma implementação), combine as incrementais orientadas pelo registo de alterações com uma nova varredura completa periódica. Defina `BackupOptions.WatermarkOverride` com o carimbo temporal da última varredura com cobertura completa e deixe `ChangeLoggedTables` por definir nessa execução: a incremental filtra então por `Timestamp` ao longo de toda a janela desde essa varredura, apanhando tudo o que o registo de alterações nunca capturou. Uma salvaguarda diária a par de incrementais horárias pelo registo de alterações é uma cadência razoável. As eliminações são a única classe de mutação sem autorreparação (uma varredura de linhas ativas não consegue ver uma linha que já não existe), e é por isso que os armazenamentos escrevem o tombstone da eliminação **antes** de eliminarem a linha de dados.

**Uma salvaguarda não substitui as incrementais anteriores a ela.** Depois de o registo de alterações ter sido purgado, não deixe nenhuma delas fora da cadeia, nem por causa das eliminações nem do estado de início de sessão. Uma salvaguarda lê as linhas que existem quando é executada, pelo que, das eliminações anteriores, contém apenas aquelas cujas entradas ainda estão no registo de alterações e, do estado de início de sessão anterior, apenas o que foi escrito desde o seu `Watermark`. Quando a salvaguarda recua o suficiente, uma fusão aceita-a sem a incremental que a precede, e uma linha eliminada antes da purga reaparece.

Todos os filtros incrementais, incluindo a salvaguarda, subtraem `BackupDefaults.WatermarkSkewMargin` (5 minutos) à marca de água; quem chama e purga o registo de alterações após uma cópia de segurança tem de limitar a purga pela mesma margem, ou elimina linhas de que a execução seguinte ainda precisa.

### Consolidações (rollups) {#rollups}

`RollupService.RollupAsync` funde uma cópia de segurança completa e as suas incrementais numa nova cópia de segurança completa; `RollupAndCleanAsync` elimina ainda as cópias de origem no final. O parâmetro opcional `newBackupId` dá nome ao resultado (null deriva um id a partir do carimbo temporal); um instantâneo retido de forma especial (por exemplo, uma consolidação semanal) tem de passar aqui o seu id, uma vez que a retenção baseada em ids lista ids físicos de cópias de segurança, e não manifestos.

Uma consolidação a que se dê um id de cópia de segurança sem manifesto e sem ficheiros, completa ou incremental, é recusada como não encontrada antes de se escrever ou eliminar seja o que for. Uma a que se dê uma incremental como cópia completa é recusada da mesma forma.

Uma consolidação recusa um ficheiro que o respetivo manifesto não lista, tal como o restauro, antes de escrever seja o que for. Isto aplica-se a um ficheiro de dados quando o manifesto regista hashes de ficheiros, regista uma cópia de segurança que não capturou nada ou foi verificado com uma `manifestKey`, e a um ficheiro `_tombstones` apenas com uma `manifestKey`: as incrementais mais antigas não registavam nenhum hash para ele. Um ficheiro de dados é o que o restauro toma como tal, qualquer ficheiro que não comece por `_` e que tenha um nome antes da extensão, pelo que um `README.md` ou um `Users.jsonl.bak` perdido é recusado. Uma cópia de segurança sem hashes e sem `manifestKey` pode conter ficheiros de dados não listados, mas cada um tem de se chamar `{table}.jsonl` ou `{table}.jsonl.gz`, para uma tabela do conjunto da cópia de segurança ou de um manifesto de origem. Quando existem os dois para a mesma tabela, uma consolidação lê apenas o `.jsonl.gz`.

Durante uma fusão, e ao restaurar uma incremental, os tombstones aplicam-se por ordem temporal: uma eliminação só remove uma linha capturada quando o `Timestamp` da linha não for posterior ao `DeletedAt` do tombstone (carimbos temporais iguais eliminam). Uma chave eliminada no início da janela e recriada mais tarde tem um tombstone e uma captura ativa, e a linha recriada sobrevive à consolidação. Os tombstones antigos sem `DeletedAt` removem incondicionalmente.

### O que uma fusão verifica {#what-a-merge-checks}

`MergeService` e `RollupService` recebem uma cópia completa e depois as suas incrementais. Antes de escreverem o que quer que seja, verificam os manifestos:

- cada entrada tem um manifesto que indica o id com que foi lido, e nenhum id é listado duas vezes;
- a primeira entrada é uma cópia completa e cada uma das seguintes uma incremental;
- todas as entradas foram feitas com o mesmo prefixo de tabela, quando os manifestos o registam. Os arquivos escritos por versões anteriores não o fazem: nesses, uma fusão avisa quando as incrementais indicam cópias completas diferentes em `ParentBackupId`;
- todas as entradas foram lidas da mesma conta de armazenamento, pelo mesmo endereço, quando os manifestos o registam (`Source`, um resumo do ponto de extremidade da conta e do prefixo de tabela; uma cópia fundida leva o da sua completa). O esquema, uma porta predefinida, as maiúsculas e minúsculas e um token SAS não fazem diferença. Uma conta que foi movida, ou a que agora se chega por outro endereço, precisa de uma nova cópia completa;
- cada incremental abrange todas as tabelas que a cópia completa lista, e todas aquelas das quais uma incremental anterior a ela contém linhas. Uma feita com um `Tables` mais restrito nada diz sobre as alterações às outras tabelas. Uma tabela entretanto eliminada do armazenamento falta da mesma forma, já que uma execução deixa de fora uma tabela que não existe: faça uma nova cópia completa. Uma tabela com registo de alterações (ver [Incrementais orientadas pelo registo de alterações](#change-log-driven-incrementals)) é diferente: uma incremental continua a listar uma eliminada, sem linhas, e não é recusada. Uma tabela eliminada e criada de novo entre duas cópias também não é. Em ambos os casos as linhas antigas ficam na fusão: faça uma nova cópia completa;
- a nenhuma incremental foi pedido que lesse uma tabela que não foi pedida à cópia completa, nem deixou de ser pedida uma que o foi. Uma execução regista em `RequestedTables` a lista que recebeu, exista ou não cada tabela, com `SigningKeys` apenas quando `IncludeSigningKeys` está ativado. A cópia completa não tem nada de uma tabela que não lhe foi pedida, pelo que se perderiam as linhas que já existiam antes de começarem as alterações da incremental. Uma incremental à qual foram pedidas menos tabelas também é recusada, porque pode ocupar o lugar de uma incremental em falta desta cadeia. Isso não faz dela parte de outra cadeia: `IncludeSigningKeys` não faz parte do âmbito do `Watermark`, pelo que, depois de o desativar, a incremental seguinte continua o mesmo `Watermark`. Faça uma nova cópia completa e deixe uma incremental assim fora da lista apenas se pertencer a uma cadeia com a sua própria cópia completa. Caso contrário, a incremental seguinte parte do `Watermark` dela: se aquela constar da lista, a fusão recusa-a por causa da falha, e se não houver nenhuma, nada nos manifestos mostra que faltam alterações. Agendamentos que só diferem em `IncludeSigningKeys` partilham um `Watermark`, pelo que os deve manter em diretórios separados. Uma tabela pedida a ambas e criada depois da cópia completa é aceite;
- nenhuma entrada lista uma tabela que uma anterior tenha com outras maiúsculas ou minúsculas (`users` depois de `Users`): uma fusão tratá-las-ia como duas tabelas, e uma eliminação registada numa poderia não chegar às linhas guardadas na outra. Faça uma nova cópia completa e mantenha a mesma grafia em `--tables` em todas as execuções;
- as incrementais são listadas da mais antiga para a mais recente, por `BackupTimestamp`;
- cada incremental regista um `Watermark`, que é até onde recuam as suas alterações, e não falta nada pelo meio: não é posterior ao `BackupTimestamp` da anterior (ser anterior é normal, como numa varredura de salvaguarda);
- a primeira incremental não foi feita antes dos dados que a completa contém, e não deixa nenhuma lacuna depois deles.

Um `ParentBackupId` diferente não é recusado, porque uma consolidação não altera o que as incrementais posteriores indicam, e uma incremental que começa enquanto uma cópia completa está a decorrer indica a completa anterior a essa. Uma cópia feita por uma versão anterior não regista `Source` e não é comparada, pelo que uma cadeia dessas cópias não é distinguida de uma com o mesmo prefixo obtida de outra conta de armazenamento: mantenha-as em armazenamentos separados, com chaves de manifesto separadas. A falta da última incremental não pode ser detetada.

As verificações de ordem e de falhas comparam o período que cada cópia abrange, não o que ela leu. Quando duas execuções se sobrepõem, ou uma execução falha depois de escrever o seu manifesto, duas cópias podem abranger o mesmo período, e a perda de uma delas pode passar despercebida. Se a perdida era a única varredura completa de `Users` desse período e a outra leu `Users` do registo de alterações, o estado de início de sessão escrito nessa altura, que uma execução pelo registo de alterações não contém (ver [Varredura completa de salvaguarda](#full-scan-backstop)), falta sem qualquer aviso. Não deixe que execuções de uma mesma cadeia se sobreponham, e dê a cada agendamento o seu próprio diretório ou prefixo de tabela.

Quando a cópia completa regista `RequestedTables`, uma incremental feita depois de o conjunto de tabelas mudar não pode ser fundida sobre ela: após uma atualização que acrescente uma tabela ao conjunto predefinido, depois de acrescentar ou retirar uma tabela de `Tables`, ou depois de ativar ou desativar `IncludeSigningKeys`. Faça uma nova cópia completa. Com o destino de sistema de ficheiros, uma lista `Tables` que ainda não tenha sido executada ali inicia normalmente por si só uma nova cópia completa, porque o `Watermark` é guardado por prefixo de tabela e lista. Não o faz quando o diretório tem um `.lastbackup` sem âmbito, escrito por execuções sem prefixo de tabela nem lista: uma execução sem `Watermark` próprio recorre a ele, tenha ou não o anfitrião um prefixo de tabela, e faz uma incremental. Uma incremental com menos tabelas do que a sua completa surge, em vez disso, por se desativar `IncludeSigningKeys`, por se dar uma lista `Tables` a um anfitrião que executava o conjunto predefinido quando se aplica esse recurso, por uma tabela sair do conjunto predefinido, com um destino que ignora o âmbito do `Watermark`, ou com `WatermarkOverride`. Uma cópia completa feita por uma versão anterior não regista nenhuma lista: sobre ela, uma incremental com mais tabelas é fundida com um aviso, e uma a que falte uma tabela que a cópia completa lista continua a ser recusada. O `BackupService` avisa através de `OnWarning` quando uma incremental lê uma tabela que não foi pedida à cópia completa que ela segue, ou não lê uma que lhe foi pedida (ou, se essa cópia não registar nenhuma lista, uma que ela contém), para que se possa fazer uma nova cópia completa antes de uma fusão recusar as duas. Fá-lo desde que consiga ler o manifesto dessa cópia: através de `ChainSource`, ou através do destino se este também for uma origem. A ferramenta de cópia de segurança fá-lo. Quando uma consolidação eliminou essa cópia completa, só avisa se nenhuma cópia completa presente servir, contando as do mesmo prefixo de tabela e da mesma conta de armazenamento e as que não registam nenhum dos dois, tal como as versões anteriores as escreviam. O aviso só indica o nome de uma cópia completa se ela registar o prefixo de tabela e a conta de armazenamento da própria execução. Um diretório pode conter cópias de outros hosts, por isso, para qualquer outra cópia completa, não dá o nome e diz porquê. Uma cópia completa com lista serve se lhe foram pedidas as mesmas tabelas. Uma sem lista serve se não contiver nada que a incremental não leia e se os seus dados não terminarem antes do momento em que a cópia de origem foi feita. Uma assim pode ser de outra cadeia, deixada por uma versão anterior, e então nada é dito, embora uma fusão recuse a incremental com a sua própria cópia completa.

Uma cópia fundida ou consolidada regista os `RequestedTables` da sua cópia completa, e não o que foi pedido às suas incrementais. As cópias feitas por versões anteriores não registam nenhum, e uma cadeia em que falte a alguma entrada é fundida com um aviso. Quando a cópia completa o regista, continua a verificar-se que nenhuma incremental tem tabelas a mais, pela sua própria lista ou, na falta dela, pelas tabelas que lista, e que não tem tabelas a menos apenas quando regista uma lista. Quando a completa não o regista, nada é recusado por este motivo, pois uma tabela que ela não lista pode simplesmente não ter existido. Aquilo de que uma fusão ou consolidação avisou não fica registado no resultado: uma consolidação que avisou quando foi feita nada diz quando mais tarde é fundida ou restaurada sozinha, por isso leia os seus avisos nessa altura.

O `Watermark` só é certo para as tabelas que a cópia completa lista. Para uma que aparece pela primeira vez depois da cópia completa, uma incremental à qual ela não foi pedida poderia ocupar o lugar de uma em falta à qual foi; a comparação das tabelas pedidas só o impede quando tanto a cópia completa como a incremental registam uma lista.

Há dois tipos de entrada que são recusados e podem ser deixados fora da lista. Uma cópia sem manifesto não terminou: o manifesto é escrito no fim, e a marca de água só avança depois dele, pelo que a incremental seguinte abrange a mesma janela. Um host que construa a sua lista a partir dos ids existentes no armazenamento tem de as ignorar, ou todas as consolidações posteriores são recusadas. E uma incremental que começou pouco antes da cópia completa a seguir à qual é listada: a completa e a incremental seguinte contêm tudo o que ela contém. Os ids têm precisão ao segundo e ordenam a completa primeiro, pelo que isto acontece quando ambas estão agendadas para o mesmo momento. Isto não se aplica a uma consolidação: uma incremental recusada por ser anterior aos dados desta pode conter alterações que faltam à consolidação.

Uma cópia completa feita entre duas incrementais avança a marca de água, pelo que uma cadeia não a pode ultrapassar: o que mudou entre a última incremental anterior a essa completa e a própria completa não está em nenhuma incremental. Comece a fusão seguinte a partir da completa mais recente.

Uma cópia fundida ou consolidada regista em `Watermark` onde terminam os seus dados. As consolidações feitas por versões anteriores não o faziam: considera-se que uma delas contém dados até ao momento em que foi escrita, pelo que uma incremental feita antes é recusada, e uma que falte entre a última entrada da consolidação e esse momento não é detetada.

Para uma cadeia que tenha verificado à mão, `AllowUncheckedChain` (em ambos os serviços, desativado por predefinição) mantém apenas a primeira destas verificações e a recusa de uma incremental passada como cópia completa, e comunica cada utilização através de `OnWarning`. Isso levanta as verificações dos modos das entradas, do prefixo de tabela, de `Source`, das tabelas abrangidas e pedidas, das maiúsculas e minúsculas dos nomes de tabela, da ordem e das lacunas. Não levanta a recusa de uma entrada não cifrada.

As verificações só valem o que valerem os manifestos. Passe a chave de manifesto (`manifestKey`; `MergeToCallbackAsync` tem uma sobrecarga que a aceita) para que cada um seja primeiro autenticado; sem ela, um manifesto é aceite tal como for encontrado.

Com uma `encryptionKey`, todas as entradas têm de estar cifradas. Uma entrada cujo manifesto não registe nenhuma chave de conteúdo é recusada antes de se escrever ou eliminar o que quer que seja, tal como um restauro a recusa. Para arquivos anteriores à cifragem das cópias, ative `AllowUnencrypted` (em ambos os serviços, desativado por predefinição): cada entrada nessas condições é comunicada através de `OnWarning`, e o que é escrito fica cifrado. Uma consolidação cujas entradas remontem a antes de ativar a cifragem precisa desta opção.

Uma fusão ou consolidação não escreve por cima de nenhuma das suas entradas: um id de saída igual ao de uma entrada, sem distinguir maiúsculas de minúsculas, é recusado antes de se escrever o que quer que seja, quer tenha sido passado como `newBackupId`, quer derivado da hora (`RollupService` espera pelo segundo seguinte em vez de derivar o id de uma entrada). Uma cópia que já exista com o id de saída e que não seja uma entrada continua a ser substituída: os ficheiros com o mesmo nome são substituídos e qualquer outro ficheiro fica onde está, sem constar do novo manifesto.

`RollupAndCleanAsync` só elimina as entradas depois de ter relido a nova cópia e de a ter conferido com o respetivo manifesto: os hashes dos ficheiros, a ausência de ficheiros de dados ou de tombstones não listados e o MAC quando é dada uma chave de manifesto. A leitura é feita através da origem; se o destino for outro armazenamento, defina `RollupService.VerifySource` com uma origem sobre ele.

## Docker {#docker}

A ferramenta de cópia de segurança inclui um Dockerfile (`tools/Authagonal.Backup/Dockerfile`) para ser executada em CI ou sem instalar o SDK do .NET:

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

A ferramenta de restauro não tem imagem; execute-a com o SDK do .NET (`dotnet run --project tools/Authagonal.Restore`).

## Agendar cópias de segurança {#scheduling-backups}

Em produção, execute a ferramenta de cópia de segurança de forma agendada (por exemplo, completa diária + incremental horária):

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

Os anfitriões que incorporam a biblioteca executam normalmente incrementais horárias com o caminho do registo de alterações ativado, uma varredura completa de salvaguarda diária e consolidações periódicas para limitar a cadeia de incrementais.

Para conhecer o design por trás destas cópias de segurança, consulte [Fazendo Backup do Azure Table Storage: Uma Abordagem Prática](whitepaper-table-storage-backup).

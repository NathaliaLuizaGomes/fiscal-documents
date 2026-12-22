# ADR 0004: Processamento seguro de XML fiscal

- **Status:** Aceito para os perfis limitados abaixo.
- **Data:** 2026-12-22

## Contexto e decisão

A ingestão recebe bytes não confiáveis e precisa extrair identidade e dados administrativos sem modificar o original. O processamento foi implementado na Infrastructure com `System.Xml`, sem bibliotecas de parsing adicionais ou chamadas de rede. Não substitui validação fiscal nem comprova autenticidade.

`FiscalXmlProcessor` lê o XML uma vez, com `XmlReader`, verifica limites antes de materializar cada elemento e preserva apenas os atributos necessários à extração. `FiscalXmlStrategyFactory` seleciona a estratégia pelo nome qualificado da raiz; cada estratégia verifica versão, hierarquia e cardinalidade dos campos necessários. Não são utilizados `LocalName` isolado para selecionar documentos ou campos, nem buscas genéricas para extrair valores fiscais. A factory rejeita mais de um documento principal reconhecido. A Application continua coordenando hash, idempotência e persistência transacional dos bytes e da Outbox.

## Perfis e fontes oficiais

| Perfil implementado | Raízes e namespace | Fonte técnica |
|---|---|---|
| NFe 4.00, chaves numéricas | `NFe`, `nfeProc`; `http://www.portalfiscal.inf.br/nfe` | [Pacote oficial 010i v1.03, NT 2025.002 v1.60 e NT 2026.011 v1.00](https://www.nfe.fazenda.gov.br/portal/exibirArquivo.aspx?conteudo=2ZYbFrRFKL8%3D), `leiauteNFe_v4.00.xsd` e `tiposBasico_v4.00.xsd` |
| CTe 4.00, chaves numéricas | `CTe`, `cteProc`; `http://www.portalfiscal.inf.br/cte` | [Pacote oficial 4.00, NT 2026.001 v1.01 corrigido](https://www.cte.fazenda.gov.br/portal/exibirArquivo.aspx?conteudo=2oAI3pZFSWk%3D), `cteTiposBasico_v4.00.xsd`, `tiposGeralCTe_v4.00.xsd` e `procCTe_v4.00.xsd` |
| NFS-e nacional 1.01, prestador identificado | `NFSe`; `http://www.sped.fazenda.gov.br/nfse` | [Documentação nacional de produção](https://www.gov.br/nfse/pt-br/biblioteca/documentacao-tecnica/documentacao-atual) e [schemas nacionais 1.01](https://www.gov.br/nfse/pt-br/biblioteca/documentacao-tecnica/documentacao-atual/esquemas-xsd-v1.01-20260209.zip/@@download/file), `NFSe_v1.01.xsd`, `tiposComplexos_v1.01.xsd` e `tiposSimples_v1.01.xsd` |

Fontes consultadas em 22/12/2026. A NFS-e nacional 1.01 é somente um dos padrões existentes; a documentação oficial também apresenta a versão 1.02, não suportada aqui. Lotes, eventos, cancelamentos, inutilizações, consultas, DPS isolada, RPS, CT-e OS, CT-e simplificado, layouts municipais e demais versões não são suportados. A DPS inserida em uma NFSe é consultada como parte da nota emitida, não aceita como documento principal.

Os schemas atuais de NFe e CTe 4.00 permitem letras em parte da **chave de acesso** de 44 posições. O Domain atual aceita somente 44 dígitos ASCII; por decisão aprovada, chaves alfanuméricas estruturalmente compatíveis são rejeitadas como perfil não suportado, sem alteração ou conversão. Suportá-las é evolução futura que exige revisão do Domain e da persistência. Essa restrição não se aplica aos **identificadores administrativos**: CNPJ, CPF, NIF e identificador estrangeiro são tratados como strings, conforme os campos reconhecidos e as invariantes do Domain.

O schema nacional permite `prest/cNaoNIF` no lugar de identificador. Como `IssuerTaxId` é obrigatório no Domain e no banco, esse perfil é rejeitado como não suportado, sem substituir o identificador pelo código de ausência. Suporte futuro exige revisão do modelo e schema. Para um tomador com `cNaoNIF`, `RecipientTaxId` permanece nulo.

## Mapeamento

Os caminhos abaixo são relativos ao elemento de informações do documento, com namespace explícito. Campos opcionais não informados permanecem nulos. `Description` é sempre nulo; informações complementares não são copiadas.

| Campo | NFe `infNFe` | CTe `infCte` | NFS-e `infNFSe` |
|---|---|---|---|
| Identidade | `Id`, removendo somente `NFe` | `Id`, removendo somente `CTe` | `Id`, removendo somente `NFS`; 50 dígitos |
| `IssuerTaxId` | `emit/CNPJ` ou `emit/CPF` | `emit/CNPJ` ou `emit/CPF` | `DPS/infDPS/prest/CNPJ`, `CPF` ou `NIF` |
| `RecipientTaxId` | `dest/CNPJ`, `CPF` ou `idEstrangeiro` | `dest/CNPJ` ou `dest/CPF` | `DPS/infDPS/toma/CNPJ`, `CPF` ou `NIF` |
| `StateCode` | `emit/enderEmit/UF`, quando presente | `emit/enderEmit/UF`, quando presente | `null` |
| `IssuedAt` | `ide/dhEmi` | `ide/dhEmi` | `dhProc`, geração da NFS-e |
| `TotalAmount` | `total/ICMSTot/vNF` | `vPrest/vTPrest` | `DPS/infDPS/valores/vServPrest/vServ`, valor bruto do serviço |

No CTe, `dest` é o destinatário do transporte no schema; remetente, expedidor, recebedor e tomador não são usados como substitutos. Na NFS-e, a UF não é inferida do código municipal ou do emitente da nota, que pode não ser o prestador.

Para a NFS-e nacional 1.01, o mapeamento de `infNFSe/dhProc` para `IssuedAt` é uma aproximação semântica aprovada. O XSD descreve `dhProc` como data e hora de validação da DPS e geração da NFS-e, não como um campo denominado data de emissão. Já `infDPS/dhEmi` é a data de emissão da declaração, não da nota, e não substitui `dhProc`. Os filtros por emissão usam `dhProc` nesse perfil. Essa aproximação, os perfis e os erros deverão constar na futura documentação Swagger.

Quando o grupo de destinatário ou tomador está presente, sua escolha de identificação é exigida. O identificador estrangeiro vazio da NFe e o CNPJ vazio do destinatário do CTe, permitidos pelos schemas consultados, são representados como `null`.

Para a NFS-e, `FiscalIdentity.CreateNfse("nfse-nacional", chave)` combina um escopo estável com os 50 dígitos do atributo `infNFSe/@Id`. O schema descreve a composição da chave incluindo município, ambiente, inscrição, número, ano/mês, código numérico e dígito verificador. Exemplo exclusivamente sintético: escopo `nfse-nacional` e identificador `00000000000000000000000000000000000000000000000005`. O processador não valida fiscalmente os componentes nem a autenticidade da chave.

Nos envelopes `nfeProc` e `cteProc`, a versão 4.00 e a ocorrência única do documento e protocolo são exigidas; `infProt/chNFe` ou `chCTe` deve coincidir com a chave do documento. A presença ou coerência do protocolo não prova autorização.

## Segurança e conversões

- `XmlReaderSettings` usa `DtdProcessing.Prohibit`, `XmlResolver = null`, `ValidationType.None` e conformidade de documento único. Não carrega schemas informados pelo XML, DTDs ou referências externas; XInclude não é processado.
- A Application limita inicialmente a entrada a **5 MiB de bytes**, configuráveis no handler, antes do hash ou parsing. Independentemente disso, o processador limita **5.242.880 caracteres**, **128 níveis de elementos**, **100.000 elementos** e **200.000 nós lidos**. Os limites de caracteres e estrutura são políticas de proteção, não limites fiscais oficiais; podem rejeitar documentos que caibam no limite de bytes. A leitura interrompe antes de materializar o elemento que excederia a profundidade ou a quantidade.
- Fragmentos de texto são adicionados como nós separados para evitar concatenações repetidas durante a leitura; o valor textual extraído permanece concatenado. Os limites não eliminam todo risco de consumo de recursos.
- O processador isolado depende do chamador para limitar bytes; o handler existente aplica essa política. Cancelamento é observado entre leituras e propagado.
- `XmlReader` detecta encoding pela declaração e pelo BOM. Não há transcodificação prévia nem serialização para persistência. A Application calcula SHA-256 e persiste sua cópia dos bytes originais; diferenças de encoding, whitespace ou envelope podem produzir conflito de identidade, sem demonstrar fraude.
- Datas exigem data e hora com offset explícito ou `Z`; são interpretadas com cultura invariável e no máximo sete casas fracionárias, preservando o offset. Não é utilizado o fuso local nem há substituição por data corrente.
- Valores usam `decimal` e cultura invariável. Escala ou coeficiente não representáveis são rejeitados antes da conversão, sem arredondamento silencioso; não se substitui ausência por zero.
- Não são registrados XML, identificadores, hash, valores ou mensagens internas de exceção. O pipeline existente registra somente informações operacionais.

`InvalidXml` cobre XML malformado, rejeições de segurança e estrutura/campos incompatíveis com o perfil; `UnsupportedDocumentType` cobre raiz, namespace, versão ou perfis explicitamente não suportados. O contrato atual não diferencia externamente as subcategorias de `InvalidXml`. Erros inesperados e cancelamento são propagados. `EmptyDocument` e `DocumentTooLarge` são definidos antes do processador pelo handler.

## Testes, alternativas e limites

Testes NUnit exercitam perfis, protocolos, campos, codificações, cultura, limites, namespace, DTD/XXE, ambiguidades, cancelamento e os dois perfis restritos. Testes PostgreSQL descartáveis integram Application, processador, stores e Outbox, verificando bytes, hash, consultas, duplicidade, conflito e ausência de escritas em falhas.

Validação integral por XSD foi adiada: distribuir e manter os schemas, versões, licenças e imports locais exigiria decisão adicional. Os exemplos em `samples/xml` demonstram a estrutura mínima extraída; **não são documentos completos validados por XSD nem notas autorizadas**. Não há validação cadastral ou fiscal, de assinatura digital, de autorização na SEFAZ ou de autenticidade. A estratégia rejeita versões desconhecidas em vez de fazer fallback, e sua cobertura não se estende automaticamente a todo layout oficial nem a todas as combinações possíveis.

# Licenciamento (etapa 9)

O CodeControl DataHub confere a licença **no serviço do Windows** (ou no motor integrado à interface, quando
não há serviço), sem internet. A interface só mostra a situação e envia a chave para ativar.

## Edições (limites provisórios, seção 30)

| Edição | Variáveis | Dispositivos | Recursos |
|---|---|---|---|
| FREE | 10 | 2 | básicos (aquisição, histórico local, visualização, exportação) |
| STARTER | 100 | 10 | + variáveis calculadas, relatórios |
| PROFESSIONAL | 1.000 | sem limite | + bancos externos, alarmes, republicação MQTT |
| ENTERPRISE | personalizado | personalizado | tudo, inclusive protocolos avançados futuros |

Os limites ficam em `src/CodeControl.Core/Licensing/License.cs` (`LicenseEditions.Of`).

## Como funciona

- **Avaliação:** 30 dias com tudo liberado a partir da primeira execução (data gravada em `config.db`).
  Depois, sem licença, vale a FREE.
- **Modo de desenvolvimento:** compilação Debug ou `CODECONTROL_LICENSE_MODE=development` libera tudo.
- **Licença:** texto assinado `CCDH-LIC-1.<conteúdo>.<assinatura>` (ECDSA P-256 + SHA-256, como um JWT ES256),
  emitido para o **código da máquina** mostrado em Sistema › Licenciamento (hash do MachineGuid do Windows).
  Fica em `<pasta de dados>\config\license.cclic`.
- **Limites:** o cadastro recusa dispositivos/variáveis além do limite e recursos fora da edição, com mensagem.
  Se o cadastro já passar do limite (ex.: fim da avaliação), o motor deixa de adquirir os itens **mais novos**.
  Nada é apagado: cadastro, históricos, relatórios e exportação continuam disponíveis.
- Uma licença vencida ou inválida volta para avaliação/FREE; não interrompe o serviço.

## Emitir licenças

A chave privada nunca entra no repositório nem no executável. O produto só tem a pública
(`src/CodeControl.Infrastructure/Licensing/LicensePublicKey.cs`). A chave pública que vem no repositório é
provisória e a privada dela foi descartada: até você gerar o seu par, só valem avaliação e FREE.

```powershell
# 1. Uma vez: gerar o par de chaves (guarde emissor.pem em local seguro, com cópia) e regravar a chave pública
dotnet run --project tools/CodeControl.LicenseTool -- keygen --private C:\chaves\emissor.pem `
    --update-source src/CodeControl.Infrastructure/Licensing/LicensePublicKey.cs
# 2. Recompilar e gerar o pacote (o CI faz isso a cada push)

# 3. Para cada cliente: ele envia o código da máquina (Licenciamento › Copiar)
dotnet run --project tools/CodeControl.LicenseTool -- issue --private C:\chaves\emissor.pem `
    --machine ABCD-EFGH-JKLM-NPQR --customer "Indústria Exemplo" --edition professional `
    --expires 2027-12-31 --out cliente.cclic
# Opcionais: --max-variables 5000 --max-devices 50 --feature Alarms (recursos extras)

# Conferir um arquivo
dotnet run --project tools/CodeControl.LicenseTool -- verify --license cliente.cclic
```

O cliente cola a chave (ou carrega o arquivo `.cclic`) em Sistema › Licenciamento › Ativar. Ativar exige a
permissão "Alterar configurações" e fica na auditoria.

## Previsto, ainda não feito

- Ativação online opcional e servidor de licenças (a estrutura já aceita: é só outro emissor da mesma chave).
- Proteção contra reinício da avaliação apagando o `config.db` (hoje a data fica no próprio banco).

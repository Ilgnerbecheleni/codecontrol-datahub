# API REST (etapa 10)

API local **somente leitura** para integrar o DataHub a MES, ERP, painéis web e scripts. Roda no serviço
(Windows ou gateway Linux), com o Kestrel do próprio .NET: sem IIS, sem navegador, sem dependência externa.

## Ligar

Sistema > Configurações > **API REST**:
1. **Gerar novo token** e copiar (o DataHub guarda só o hash SHA-256; o texto não aparece de novo).
2. Marcar **Ligar a API REST**, escolher a porta (padrão 8095) e, se for acessada de outros computadores,
   **Aceitar acesso da rede** (libere a porta no firewall).
3. **Salvar**. O serviço confere a configuração a cada 3 s: ligar, desligar, trocar porta ou token valem sem
   reiniciar. Trocar o token invalida o anterior na hora. Tudo vai para a auditoria (sem o token).

Sem token gerado a API não liga. Desligada por padrão.

## Autenticação

Todo pedido (exceto `/health`) precisa de `Authorization: Bearer <token>` (ou `X-Api-Key: <token>`).
Sem token válido: `401`. Qualquer método diferente de GET: `405`. Recusas são registradas no log com o IP de
origem (no máximo uma linha a cada 30 s), nunca com o token.

> **Por que SHA-256 e não PBKDF2?** O token tem 256 bits aleatórios: não existe dicionário para atacar, então
> um hash lento não acrescenta segurança e deixaria cada pedido mais caro. Senhas de usuário continuam com
> PBKDF2. A comparação é em tempo constante (`CryptographicOperations.FixedTimeEquals`).

## Rotas

| Rota | Retorno |
|---|---|
| `GET /health` | `{"status":"ok"}` (sem token; para monitoramento) |
| `GET /api/v1` | versão e lista de rotas |
| `GET /api/v1/status` | estado da aquisição, leituras/s, totais, descartes, nº de dispositivos e variáveis |
| `GET /api/v1/devices` | dispositivos com estado, endereço, última comunicação, taxa de sucesso e último erro |
| `GET /api/v1/variables[?device={id}]` | variáveis com valor atual, qualidade, horário, unidade e dispositivo |
| `GET /api/v1/variables/{id}` | uma variável (`404` se não existir) |
| `GET /api/v1/history/{id}?from=&to=&limit=` | registros brutos do histórico local (padrão: última hora, até 1.000; máx. 31 dias e 10.000) |

Exemplo:

```bash
curl -H "Authorization: Bearer ccdh_..." http://127.0.0.1:8095/api/v1/variables
```

```json
[{"id":"…","name":"Velocidade da esteira","deviceId":"…","device":"CompactLogix linha 1","group":"Rockwell",
  "unit":"m/min","dataType":"Float32","value":12.5,"quality":"Good","timestamp":"2026-12-22T10:41:26Z","writable":false}]
```

`value` vem como número, booleano, texto ou `null` (sem leitura). Nunca há valor inventado: sem leitura
válida, `value` é `null` e `quality` diz o motivo (`Bad`, `Stale`, `Uncertain`, `Disabled`).

## Limites desta versão

- Só leitura (escrita no CLP pela API fica para quando houver usuários/escopos por token).
- Um token por instalação. HTTP sem TLS: use na rede da planta ou atrás de um proxy reverso com HTTPS.
- No modo integrado (sem o serviço instalado) a API não é servida.

Testes: `RestApiTests` (integração, HTTP real) e o teste de fumaça com o serviço instalado (`/api/v1/variables`
com e sem token).

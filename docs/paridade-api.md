# Paridade de contrato: Nest x .NET

Gerado por `tools/api_parity.py` a partir dos dois `openapi.json` (método + caminho; parâmetros normalizados).
Guia do Strangler Fig: um módulo com 100% pode ter o tráfego roteado para a API .NET no BFF.

**Cobertura geral: 282 de 282 operações do Nest (100%).** A API .NET tem 7 operações que o Nest não tem (rotas novas ou desvios documentados nas ADRs).

| Módulo | Nest | Já no .NET | % | Situação |
|---|---:|---:|---:|---|
| `analytics` | 3 | 3 | 100% | pronto para rotear |
| `assembly-jobs` | 6 | 6 | 100% | pronto para rotear |
| `audit` | 1 | 1 | 100% | pronto para rotear |
| `auth` | 13 | 13 | 100% | pronto para rotear |
| `availability` | 1 | 1 | 100% | pronto para rotear |
| `billing` | 6 | 6 | 100% | pronto para rotear |
| `campaigns` | 8 | 8 | 100% | pronto para rotear |
| `cash-sessions` | 5 | 5 | 100% | pronto para rotear |
| `categories` | 6 | 6 | 100% | pronto para rotear |
| `collections` | 8 | 8 | 100% | pronto para rotear |
| `commercial` | 8 | 8 | 100% | pronto para rotear |
| `compositions` | 6 | 6 | 100% | pronto para rotear |
| `coupons` | 6 | 6 | 100% | pronto para rotear |
| `crm` | 3 | 3 | 100% | pronto para rotear |
| `custom-orders` | 6 | 6 | 100% | pronto para rotear |
| `custom-quotes` | 4 | 4 | 100% | pronto para rotear |
| `customers` | 1 | 1 | 100% | pronto para rotear |
| `daily-pick` | 1 | 1 | 100% | pronto para rotear |
| `delivery-capacity` | 4 | 4 | 100% | pronto para rotear |
| `delivery-log` | 4 | 4 | 100% | pronto para rotear |
| `delivery-promises` | 1 | 1 | 100% | pronto para rotear |
| `delivery-slots` | 1 | 1 | 100% | pronto para rotear |
| `delivery-zones` | 5 | 5 | 100% | pronto para rotear |
| `events` | 7 | 7 | 100% | pronto para rotear |
| `finance` | 17 | 17 | 100% | pronto para rotear |
| `fiscal` | 4 | 4 | 100% | pronto para rotear |
| `fulfillments` | 3 | 3 | 100% | pronto para rotear |
| `health` | 3 | 3 | 100% | pronto para rotear |
| `i18n` | 5 | 5 | 100% | pronto para rotear |
| `integrations` | 2 | 2 | 100% | pronto para rotear |
| `inventory-items` | 6 | 6 | 100% | pronto para rotear |
| `inventory-source` | 3 | 3 | 100% | pronto para rotear |
| `loyalty` | 9 | 9 | 100% | pronto para rotear |
| `metrics` | 4 | 4 | 100% | pronto para rotear |
| `notification-templates` | 3 | 3 | 100% | pronto para rotear |
| `operations` | 2 | 2 | 100% | pronto para rotear |
| `orders` | 13 | 13 | 100% | pronto para rotear |
| `payments` | 4 | 4 | 100% | pronto para rotear |
| `permissions` | 1 | 1 | 100% | pronto para rotear |
| `pickup-points` | 5 | 5 | 100% | pronto para rotear |
| `privacy` | 4 | 4 | 100% | pronto para rotear |
| `products` | 6 | 6 | 100% | pronto para rotear |
| `reviews` | 11 | 11 | 100% | pronto para rotear |
| `settings` | 3 | 3 | 100% | pronto para rotear |
| `showcase` | 5 | 5 | 100% | pronto para rotear |
| `stock` | 13 | 13 | 100% | pronto para rotear |
| `storage` | 2 | 2 | 100% | pronto para rotear |
| `storefront-stats` | 1 | 1 | 100% | pronto para rotear |
| `substitution-policy` | 2 | 2 | 100% | pronto para rotear |
| `substitutions` | 5 | 5 | 100% | pronto para rotear |
| `tenants` | 20 | 20 | 100% | pronto para rotear |
| `users` | 9 | 9 | 100% | pronto para rotear |
| `whatsapp` | 3 | 3 | 100% | pronto para rotear |

## Operações do Nest ainda ausentes nos módulos parciais

## Só na API .NET

- `GET /api/v1/custom-quotes/{}`
- `GET /api/v1/orders/{}/substitutions`
- `GET /api/v1/platform/outbox`
- `POST /api/v1/platform/outbox/{}/retry`
- `GET /api/v1/settings/payments`
- `PUT /api/v1/settings/payments`
- `GET /api/v1/substitutions/{}`

## O que ficou de fora nos módulos de comunicação, integrações e fiscal

- **integrations**: despachante portado (`WebhookDispatchJob`, a cada 10 s): `order.created` e `order.status_changed` com o corpo do Nest (`{orderId, origin, status, paymentStatus, total}`), além de `payment.paid`, `refund.requested` e `refund.completed`; assinatura `x-flora-signature: sha256=<HMAC>`, até 6 tentativas com backoff (30 s · 2ⁿ⁻¹, teto 1 h), `failing` após 3 falhas seguidas, log em `delivery_attempts`. Os demais tipos de `INTEGRATION_EVENT_TYPES` (catálogo, estoque, entrega...) ainda não são emitidos pelo .NET, e a DLQ não publica `webhook.dead-lettered` (só log de erro). Desvio: reativar o webhook volta o estado para `healthy` (o Nest só voltava na primeira entrega).
- **fiscal**: portados perfil, retry e cancel. Não foram portados o worker de emissão (outbox `fiscal.emit` + chamada `emit` ao provedor; após o retry o documento fica `pendente`) nem a checagem "N produto(s) ativo(s) sem tributação completa", porque o `Product` do .NET não tem campos fiscais. O cancelamento usa `IFiscalProvider` (HTTP neutro, `Fiscal:ProviderUrl`/`Fiscal:ProviderToken`); sem configuração responde 503.
- **whatsapp**: só as 3 rotas públicas do contrato (config e conversas); o envio/recebimento de mensagens não existe.
- **i18n**: os e-mails do .NET ainda não consomem os overrides.
- **privacy**: contas de fidelidade não são alteradas pela eliminação.

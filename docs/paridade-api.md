# Paridade de contrato: Nest x .NET

Gerado por `tools/api_parity.py` a partir dos dois `openapi.json` (método + caminho; parâmetros normalizados).
Guia do Strangler Fig: um módulo com 100% pode ter o tráfego roteado para a API .NET no BFF.

**Cobertura geral: 200 de 282 operações do Nest (70%).** A API .NET tem 7 operações que o Nest não tem (rotas novas ou desvios documentados nas ADRs).

| Módulo | Nest | Já no .NET | % | Situação |
|---|---:|---:|---:|---|
| `analytics` | 3 | 3 | 100% | pronto para rotear |
| `audit` | 1 | 1 | 100% | pronto para rotear |
| `auth` | 13 | 13 | 100% | pronto para rotear |
| `cash-sessions` | 5 | 5 | 100% | pronto para rotear |
| `categories` | 6 | 6 | 100% | pronto para rotear |
| `collections` | 8 | 8 | 100% | pronto para rotear |
| `commercial` | 8 | 8 | 100% | pronto para rotear |
| `coupons` | 6 | 6 | 100% | pronto para rotear |
| `crm` | 3 | 3 | 100% | pronto para rotear |
| `custom-orders` | 6 | 6 | 100% | pronto para rotear |
| `custom-quotes` | 4 | 4 | 100% | pronto para rotear |
| `customers` | 1 | 1 | 100% | pronto para rotear |
| `daily-pick` | 1 | 1 | 100% | pronto para rotear |
| `delivery-capacity` | 4 | 4 | 100% | pronto para rotear |
| `delivery-promises` | 1 | 1 | 100% | pronto para rotear |
| `delivery-slots` | 1 | 1 | 100% | pronto para rotear |
| `delivery-zones` | 5 | 5 | 100% | pronto para rotear |
| `events` | 7 | 7 | 100% | pronto para rotear |
| `finance` | 17 | 17 | 100% | pronto para rotear |
| `health` | 3 | 3 | 100% | pronto para rotear |
| `loyalty` | 9 | 9 | 100% | pronto para rotear |
| `metrics` | 4 | 4 | 100% | pronto para rotear |
| `payments` | 4 | 4 | 100% | pronto para rotear |
| `permissions` | 1 | 1 | 100% | pronto para rotear |
| `pickup-points` | 5 | 5 | 100% | pronto para rotear |
| `products` | 6 | 6 | 100% | pronto para rotear |
| `reviews` | 11 | 11 | 100% | pronto para rotear |
| `showcase` | 5 | 5 | 100% | pronto para rotear |
| `stock` | 13 | 13 | 100% | pronto para rotear |
| `storefront-stats` | 1 | 1 | 100% | pronto para rotear |
| `substitution-policy` | 2 | 2 | 100% | pronto para rotear |
| `users` | 9 | 9 | 100% | pronto para rotear |
| `campaigns` | 8 | 7 | 87% | parcial |
| `substitutions` | 5 | 4 | 80% | parcial |
| `orders` | 13 | 10 | 76% | parcial |
| `tenants` | 20 | 6 | 30% | parcial |
| `assembly-jobs` | 6 | 0 | 0% | não portado |
| `availability` | 1 | 0 | 0% | não portado |
| `billing` | 6 | 0 | 0% | não portado |
| `compositions` | 6 | 0 | 0% | não portado |
| `delivery-log` | 4 | 0 | 0% | não portado |
| `fiscal` | 4 | 0 | 0% | não portado |
| `fulfillments` | 3 | 0 | 0% | não portado |
| `i18n` | 5 | 0 | 0% | não portado |
| `integrations` | 2 | 0 | 0% | não portado |
| `inventory-items` | 6 | 0 | 0% | não portado |
| `inventory-source` | 3 | 0 | 0% | não portado |
| `notification-templates` | 3 | 0 | 0% | não portado |
| `operations` | 2 | 0 | 0% | não portado |
| `privacy` | 4 | 0 | 0% | não portado |
| `settings` | 3 | 0 | 0% | não portado |
| `storage` | 2 | 0 | 0% | não portado |
| `whatsapp` | 3 | 0 | 0% | não portado |

## Operações do Nest ainda ausentes nos módulos parciais

<details><summary><code>campaigns</code>: 1 faltando</summary>

- `POST /api/v1/campaigns/copy`

</details>

<details><summary><code>substitutions</code>: 1 faltando</summary>

- `POST /api/v1/substitutions`

</details>

<details><summary><code>orders</code>: 3 faltando</summary>

- `POST /api/v1/orders/{}/bouquet-previews`
- `POST /api/v1/orders/{}/bouquet-previews/decision`
- `POST /api/v1/orders/{}/bouquet-previews/release`

</details>

<details><summary><code>tenants</code>: 14 faltando</summary>

- `GET /api/v1/tenants`
- `GET /api/v1/tenants/current`
- `GET /api/v1/tenants/custom-domains`
- `PATCH /api/v1/tenants/me`
- `DELETE /api/v1/tenants/me/go-live`
- `GET /api/v1/tenants/me/go-live`
- `POST /api/v1/tenants/me/go-live`
- `POST /api/v1/tenants/me/onboarding/copy`
- `GET /api/v1/tenants/public-stats`
- `GET /api/v1/tenants/tls-allowed`
- `DELETE /api/v1/tenants/{}`
- `PATCH /api/v1/tenants/{}`
- `GET /api/v1/tenants/{}/users`
- `PATCH /api/v1/tenants/{}/users/{}/password`

</details>

## Só na API .NET

- `GET /api/v1/custom-quotes/{}`
- `GET /api/v1/orders/{}/substitutions`
- `GET /api/v1/platform/outbox`
- `POST /api/v1/platform/outbox/{}/retry`
- `GET /api/v1/settings/payments`
- `PUT /api/v1/settings/payments`
- `GET /api/v1/substitutions/{}`

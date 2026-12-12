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

Nenhuma: todas as 282 operações do Nest têm rota no .NET.

## Só na API .NET

- `GET /api/v1/custom-quotes/{}`
- `GET /api/v1/orders/{}/substitutions`
- `GET /api/v1/platform/outbox`
- `POST /api/v1/platform/outbox/{}/retry`
- `GET /api/v1/settings/payments`
- `PUT /api/v1/settings/payments`
- `GET /api/v1/substitutions/{}`

## O que ficou de fora nos módulos de comunicação, integrações e fiscal

- **campaigns**: `POST /campaigns/copy` portado com a IA atrás de `ICampaignCopyGenerator` (adaptador Anthropic, `Ai:AnthropicApiKey`; sem chave responde 503 como o Nest). Limite de 10 por minuto por loja e IP (o Nest limitava por IP).

- **integrations**: o despachante de webhooks foi portado (`WebhookDispatcher`): a entrega nasce por assinatura (idempotente por assinatura + evento), tenta na hora a partir do handler da outbox e o `WebhookDispatchJob` (30 s) refaz as vencidas, com backoff de 30 s·2ⁿ⁻¹ (teto de 1 h), 6 tentativas e fila de mortas (evento `WebhookDeadLettered` na outbox, que não vira webhook). Cabeçalhos e corpo iguais aos do Nest (`x-flora-signature: sha256=<hex>`, `x-flora-delivery/event/attempt`, `{id,event,occurredAt,data}`); a política de URL (HTTPS, sem credencial, sem endereço privado) é revalidada a cada entrega e o transporte só conecta em IP público e não segue redirecionamento (o Nest só olhava o literal). `lastDeliveryAt`/`endpointState` vêm da assinatura (`failing` após 3 falhas seguidas). Eventos entregues: `order.created`/`order.placed` (pedido feito), `order.status_changed`/`order.state-transitioned`, `payment.paid`, `refund.requested`/`refund.completed`, `custom-quote.*`, `composition.created`/`archived`, `bouquet-preview.*` e `substitution.proposed|approved|rejected|applied`. Também saem, no nome e corpo do Nest: `catalog.category.created|updated|disabled|deleted`, `catalog.collection.created|updated|disabled|deleted|membership-changed` (inclusive `{collectionId, removedProductId}` quando um produto é apagado), `catalog.variant.created|updated|disabled` (diff de sku/label/price/isActive; variação removida ou produto apagado = `disabled`), `inventory.balance.changed` (toda movimentação) e `inventory.lot.consumed` (saída que consumiu lotes), `delivery.slot.capacity-changed`, `delivery.blackout.created`, `delivery.slot.reserved|released`, `availability.quote.failed`, `fulfillment.*` e `assembly.planned|allocated|started|ready|blocked|cancelled`. Desvios: o .NET tem um local de estoque por loja, então `inventoryItemId` = `productId` e `locationId` = `"default"`; `inventoryPolicy` das variações é sempre `shared_product`; o .NET conta vagas por data+janela+zona (não há documento de vaga), então `slotId` é `"{data}:{janela}:{zona|all}"` e o `released` sai com `capacity: null`. Ainda não emitidos (o .NET não tem o fluxo equivalente ou ele não gera evento): `inventory.item.*`, `inventory.reservation.*`, `inventory.allocation.failed`, `inventory.reconciliation.completed`/`discrepancy.detected`, `delivery.promise.*`, `assembly.yield-calculated`, `material.consumed`/`waste.recorded`, `catalog.variant.inventory-linked`, `purchase-order.*`, `notification.*`, `conversation.*`. Desvio: reativar o webhook volta o estado para `healthy` (o Nest só voltava na primeira entrega); o `occurredAt` do corpo é o instante do envio (como no Nest).
- **fiscal**: portados perfil, retry, cancel e o worker de emissão. Pedir a emissão (`Request`, pelo retry ou sozinho quando o pagamento é confirmado e a loja tem perfil operacional) levanta `FiscalEmitRequested` na outbox; o `FiscalEmitHandler` decifra o perfil, chama `IFiscalProvider.EmitAsync` (`POST {Fiscal:ProviderUrl}/documents`, Bearer `Fiscal:ProviderToken`, chave de idempotência `order:{id}`) e leva o documento a `autorizada`. Recusa, falha ou provedor sem configuração (`Fiscal:ProviderUrl`/`ProviderToken` vazios: erro 503 do adaptador, nada de sucesso inventado) gravam `rejeitada` com o motivo e relançam; `processing` deixa `pendente` com o id do provedor ("Aguardando autorização do provedor.") e a outbox volta a perguntar. Tentativas e backoff são os da outbox (30 s·2ⁿ, 10 tentativas, depois fila de mortas com o documento `rejeitada` até alguém usar o retry). O produto tem a tributação do Nest (`ncm`, `cest`, `origem`, `cfop`, `csosn`, `cst`, `unidade`, mesmas regras de formato; o ETL traz), os itens vão ao provedor com ela, e a prontidão conta "N produto(s) ativo(s) sem tributação completa" (habilitar o perfil com isso é recusado, como no Nest). A venda no balcão pede a emissão com `fiscal` (ou, sem ele, `pdvFiscalDefault` do perfil) e `buyerCnpj` (presente = NF-e), na mesma transação da venda. Desvio: status desconhecido do provedor é recusa (o Nest tratava como autorizado). O cancelamento segue usando `IFiscalProvider` (503 sem configuração).
- **whatsapp**: só as 3 rotas públicas do contrato (config e conversas). O Nest também não envia nem recebe mensagens: quem fala com a Meta é um serviço externo, que usa as rotas `internal/whatsapp/*` (`@ServiceOnly`, fora do OpenAPI: resolve por `phoneNumberId`, conversas, handoff, consentimento, pedido, identidades). Essas rotas exigem um segredo serviço-a-serviço e um bot que não existem neste repositório, e ficam fora do contrato público; portanto não foram portadas (decisão deliberada, não pendência do contrato).
- **i18n**: os e-mails do .NET (confirmação e status do pedido, código 2FA, redefinição de senha) agora leem o catálogo `mail.json` com os overrides `api.*` do superadmin por cima (cache de 30 s já existente), na ordem override do idioma, arquivo do idioma, override e arquivo do padrão, chave crua; nunca lança. O idioma é o do destinatário (equipe) ou o padrão da loja (comprador, que não tem idioma guardado); moeda e nome vêm da loja. Os e-mails continuam em texto simples (`<b>` vira texto), sem o HTML do Nest; os demais e-mails do Nest (fidelidade, cobrança, prévia de buquê) não existem no .NET.
- **privacy**: a eliminação (pela conta e por contato) agora anonimiza as carteiras de fidelidade do titular na loja (achadas pelo e-mail da conta, o informado e os dos pedidos dele): e-mail trocado por marcador único, saldo, gasto, nível e aceite zerados, lotes baixados; o razão (sem dado pessoal) fica. O Nest não toca na fidelidade ao eliminar; aqui segue o que a LGPD pede. A exportação não inclui a carteira (o Nest também não).

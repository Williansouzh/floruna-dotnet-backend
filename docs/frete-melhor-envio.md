# Frete nacional com o Melhor Envio

Cotação de frete no checkout e (Fase 2) etiquetas, só nos planos **Profissional** e **Completo** (`PlanFeature.Shipping`).
Um app OAuth da **plataforma** atende todas as lojas; cada loja autoriza a conta dela.

## Configuração da plataforma

| Chave (env) | Para quê |
|---|---|
| `MelhorEnvio__Environment` | `sandbox` (padrão) ou `production`. Token de um ambiente não vale no outro: trocar o ambiente exige reautorizar. |
| `MelhorEnvio__ClientId` / `MelhorEnvio__ClientSecret` | Credenciais do app (Integrações → Área Dev do Melhor Envio). Segredo: só no `.env` da VPS, nunca no repositório. |
| `MelhorEnvio__RedirectUri` | IGUAL à URL de redirecionamento cadastrada no app, senão "Client invalid". Hoje: `https://floruna.com.br/api/v1/shipping/oauth/callback`. |
| `MelhorEnvio__ReturnPath` | Para onde a loja volta depois de autorizar (relativo ao endereço dela). `{status}` vira `connected` ou `error`. |
| `MelhorEnvio__UserAgent` | O Melhor Envio exige nome do app e contato técnico. |

Sem `ClientId`/`ClientSecret`/`RedirectUri`, `POST /shipping/connection/start` responde 503 `SHIPPING_NOT_CONFIGURED`.

## Fluxo

1. Painel: `PUT /shipping/settings` (origem, remetente, embalagem padrão, prazo de produção, serviços, contingência).
2. Painel: `POST /shipping/connection/start` devolve `authorizeUrl`; o lojista autoriza no Melhor Envio.
3. O Melhor Envio redireciona o navegador para `GET /shipping/oauth/callback?code&state` (anônimo). A loja vem do `state`
   (loja + validade de 15 min, cifrado com AES-GCM), então a rota não depende de sessão nem de `x-tenant-host`.
   Sempre responde 302 de volta ao painel da loja com `?melhorenvio=connected|error`.
4. Checkout: `POST /shipping/quote` `{ zipCode, items: [{ productId, quantity }] }` (anônimo, com limite de requisições).

## Cotação

- O carrinho vira **uma embalagem** (`PackageConsolidator`): o peso soma, a altura empilha, a base é a maior largura x maior
  comprimento; se a pilha passa de 105 cm, a base cresce para o volume caber. Produto sem medidas usa a embalagem padrão da loja.
- Preço e seguro vêm do catálogo, nunca do cliente. Produto inativo ou de outra loja é erro de validação.
- Cache de 10 min por loja + origem + destino + embalagem + seguro (a conta de cada loja tem preço próprio: o cache nunca
  atravessa lojas). Falha não é cacheada.
- Prazo mostrado = prazo da transportadora + `extraProductionDays`.
- Token: renovado quando falta menos de 1 dia para vencer (access 30 dias, refresh 45) e uma vez quando o serviço recusa o
  token. Uma renovação por loja de cada vez; quem espera relê a linha. Refresh recusado = `needs_reauth` (tokens apagados).

## Respostas do `quote`

| Situação | Resposta |
|---|---|
| Plano abaixo do Profissional, frete desativado, ou conta não conectada / precisa reautorizar | `available=false` + `reason` (`plan_not_allowed`, `not_enabled`, `not_connected`). O checkout segue só com entrega local/retirada. |
| Serviço fora do ar, lento (8 s) ou carrinho sem como embalar | `available=true`, `options=[]`, `fallback` = `flat_rate` (taxa de entrega das Configurações) ou `message` (não cobra e mostra a mensagem). A venda nunca trava. |
| Nenhum serviço atende o trecho | `available=true`, `options=[]`, `reason=no_service`. |

## Checkout (Fase 1c)

`POST /orders` aceita `shipping: { serviceId, document }` (além de `deliveryMethod: "entrega"` e do endereço):

- `serviceId` é o `serviceId` de uma opção da cotação, ou `fallback` para a contingência. **O valor nunca vem do cliente**: o
  servidor recota (a cotação recente sai do cache) e só aceita uma opção que ela ainda oferece; senão responde 409
  `SHIPPING_OPTION_CHANGED` e o comprador refaz a escolha. Frete nacional indisponível (plano, conta desconectada, CEP de zona
  local reservada) responde 409 `SHIPPING_UNAVAILABLE`.
- `document` é o CPF/CNPJ do destinatário (validado com dígito verificador), obrigatório para opção de transportadora e opcional
  na contingência. Retirada com frete nacional é recusada (400).
- Data e horário de entrega local não são exigidos nem gravados quando há frete nacional.
- O pedido guarda um **snapshot** em `orders.shipping` (jsonb): provedor, serviço, transportadora, tarifa cotada, prazo da
  transportadora e prazo exibido (com a produção), e o documento. A cobrança vai em `deliveryFee` (um cupom de frete grátis
  zera a cobrança, não a tarifa registrada).
- A resposta traz `shipping` com `label` ("Melhor Envio · PAC" ou "Frete a combinar") para o card do pedido. O CPF/CNPJ só
  aparece para a equipe; o comprador não o recebe de volta, e a LGPD (`ErasePersonalData`) o apaga.
- **Zona local reservada**: com `localZonePriority = local_only`, CEP dentro de uma zona de entrega ativa não recebe frete
  nacional (`reason = local_zone_only`); com `both`, as duas opções convivem.

## Etiqueta (Fase 2)

Rotas do painel (admin, plano Profissional em diante), sempre por pedido: `/api/v1/orders/{id}/shipping-label`.

| Rota | O que faz |
|---|---|
| `POST` | Gera a etiqueta. Corpo opcional `{ "invoiceKey": "<44 dígitos>" }` (só para loja em envio comercial). |
| `GET` | Estado da etiqueta (404 se o pedido ainda não tem). |
| `POST …/refresh` | Consulta o rastreio no Melhor Envio e atualiza etiqueta e pedido. |
| `DELETE` | Cancela a etiqueta. |

**Geração em passos retomáveis.** Carrinho (`POST /me/cart`) → pagamento (`/me/shipment/checkout`, usa o **saldo da carteira do
lojista no Melhor Envio**) → geração (`/me/shipment/generate`) → link de impressão (`/me/shipment/print`, modo `public`) e
rastreio (`/me/shipment/tracking`). Cada passo é gravado em `shipping_labels` ao dar certo; se um falha (saldo insuficiente, dado
recusado), o painel recebe a mensagem do Melhor Envio, `lastError` fica gravado e **repetir o `POST` retoma do passo que parou**,
sem criar outro carrinho nem pagar duas vezes. Repetir com a etiqueta já gerada devolve a mesma etiqueta. Falha só no link ou no
rastreio não desfaz a etiqueta (já está paga): `…/refresh` completa depois.

**Regras.**
- Pedido `confirmado` ou `em_preparo`, com frete do Melhor Envio (a contingência e a retirada não geram etiqueta), CPF/CNPJ do
  destinatário presente, remetente e embalagem padrão completos, conta conectada no mesmo ambiente (sandbox/produção).
- A embalagem é a mesma consolidação da cotação (peso soma, altura empilha); o seguro é o valor dos itens.
- `shippingSettings.nonCommercial` (padrão `true`): envio com **declaração de conteúdo**, sem nota. Com `false` a loja envia
  comercial e cada etiqueta exige a chave da NF-e. A chave vai em `options.invoice.key`.
- Cancelar: etiqueta paga/gerada é cancelada no Melhor Envio (reembolso do saldo em até 12 h se aprovado); recusado depois da
  coleta. O item ainda no carrinho (não pago) só sai do nosso lado. Cancelada, a etiqueta pode ser gerada de novo (mesma linha).
- Cada geração e cancelamento entra na auditoria (`shipping.label_generated`, `shipping.label_cancelled`) com o custo.

**No pedido.** `shipping` ganha `labelStatus` (`carted`, `purchased`, `generated`, `cancelled`), `trackingCode` (o comprador também
vê, para acompanhar) e `labelUrl` (só a equipe: o link tem o endereço do destinatário, e a LGPD o apaga).

**Fora do escopo.** O rastreio **não** alimenta a execução (`Fulfillment`) nem muda o status do pedido: o Fulfillment é a última
milha própria (motoboy) e continua independente. Webhook de rastreio do Melhor Envio e consulta periódica (job) ficam para depois;
hoje o painel atualiza pelo `…/refresh`.

## Pendências conhecidas

- **Callback público**: o .NET não é publicado na internet. O retorno do OAuth precisa chegar pelo BFF do site
  (`floruna.com.br/api/v1/shipping/oauth/callback`); a rota do BFF não depende de `x-tenant-host` e o domínio raiz resolve a
  loja padrão, mas o handler ignora isso e usa a loja do `state`.
- Caminho do painel em `ReturnPath` ainda não confere com a tela do front.
- Formato exato da resposta do cálculo conferido só pela documentação; validar no sandbox com uma conta autorizada.

## Validação no sandbox (14/12/2026)

Percorrido com uma conta real do sandbox (app «Floruna (sandbox)»), por chamadas diretas e pela API local:

| Etapa | Resultado |
|---|---|
| OAuth (`/oauth/authorize` + `POST /oauth/token`) | Funciona com o corpo `application/x-www-form-urlencoded` que o cliente envia; token válido por 30 dias |
| Cotação (`/shipment/calculate`) | Formato confere; PAC e SEDEX voltam com preço e prazo |
| Carrinho (`/cart`) | Aceito pelo Jadlog; os serviços dos Correios (1, 2, 17) respondem 500 «erro ao salvar o pedido no carrinho» no sandbox, com o mesmo corpo |
| Pagamento (`/shipment/checkout`), geração, impressão, rastreio, cancelamento | Formatos conferem com o parse do cliente |

Ajustes feitos a partir da validação:

- **Escopo `shipping-cancel`** faltava na autorização; sem ele o cancelamento seria recusado. Lojas já conectadas precisam reautorizar para cancelar.
- **Seguro em envio não comercial** é limitado a R$ 100,00 (`E-CRT-0001`); o valor declarado é limitado nesse teto na cotação e no carrinho, para os preços coincidirem.
- **Prazos**: o teto do `HttpClient` subiu para 90 s (pagar/gerar leva dezenas de segundos, no sandbox minutos); só a cotação mantém os 8 s do checkout, por prazo próprio.
- **Pagamento repetido**: se a resposta do pagamento se perde, o Melhor Envio já cobrou e a repetição volta 422 «já foram pagas». O cliente agora confere o rastreio e segue para a geração em vez de falhar.

Ainda não confirmado: o carrinho dos Correios (o 500 do sandbox pode ser limitação do ambiente) e o `GET /me/orders/{id}`, que exige o escopo `orders-read`.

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

## Pendências conhecidas

- **Callback público**: o .NET não é publicado na internet. O retorno do OAuth precisa chegar pelo BFF do site
  (`floruna.com.br/api/v1/shipping/oauth/callback`); a rota do BFF não depende de `x-tenant-host` e o domínio raiz resolve a
  loja padrão, mas o handler ignora isso e usa a loja do `state`.
- Caminho do painel em `ReturnPath` ainda não confere com a tela do front.
- Formato exato da resposta do cálculo conferido só pela documentação; validar no sandbox com uma conta autorizada.

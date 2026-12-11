# ADR 0017 — Vitrine pública: campanhas, avaliações, retirada e leituras da home

- **Status:** aceita
- **Data:** 2026-12-11

## Contexto

As rotas que a vitrine chama a cada visita (`campaigns/active`, `reviews/featured`, `daily-pick`,
`storefront-stats`, `showcase`) ainda iam para o Nest. Elas formam o módulo `Storefront` (Domain, Application,
Infrastructure), com o mesmo método, caminho e envelope do Nest.

## Decisões

1. **Contrato igual ao do Nest**, inclusive nas esquisitices que o front usa: `campaigns/active` devolve
   `{campaign:null, products:[]}` em vez de 404; `daily-pick` devolve `{product:null, availableUntil:null}`;
   `PATCH /reviews/{id}/pin` com corpo vazio fixa (só `"pinned": false` desafixa); `DELETE /reviews/{id}` é 204 e
   os outros `DELETE` são 200 com `{success:true}`.
2. **Desvios de segurança, deliberados:**
   - os produtos de `campaigns/active` e `daily-pick` saem como na listagem pública do catálogo, **sem `cost`**
     (o Nest serializava o documento inteiro do produto);
   - `customerEmail` da avaliação só aparece nas listas da equipe (`pending`/`approved` e nas respostas das ações
     de moderação); a lista pública e o depoimento da home nunca o expõem (o Nest vazava o e-mail de quem avaliou).
3. **Estado da campanha é derivado** (`draft`/`scheduled`/`active`/`ended`) de `published` + janela; não há job para
   ligar/desligar. Havendo sobreposição, vale a que termina antes. O slug é único por loja.
4. **Avaliação é compra verificada:** pedido entregue, token do link de acompanhamento e produto do pedido. O nome
   vem do pedido, nunca do formulário. Uma por (pedido, produto), garantida também por índice único.
5. **Arranjo do dia no relógio da loja:** o prazo (`availableUntil`) é a hora de corte no fuso da loja; passou do
   corte, está fora do ar ou esgotado, a seção some. A escolha fica em `storefront_settings`, gravada pelo
   `SetDailyPickCommand` (o `PUT /settings`, ainda não portado, deve despachá-lo).
6. **`showcase` é global** (landing da plataforma, gerida pelo superadmin), por isso não é `ITenantOwned`. Todo o
   resto do módulo é por loja e passa pelo filtro de tenant do `DbContext`.
7. **Pontos por avaliação aprovada ainda não existem.** No Nest, aprovar credita pontos de fidelidade conforme o
   esforço (texto, foto). A fidelidade do .NET só tem cashback, sem pontos, então `pointsAwarded` sai sempre `0`.
   Fica para quando os pontos forem portados; o gancho natural é o `ApproveReviewCommand`.

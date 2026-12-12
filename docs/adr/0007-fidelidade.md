# ADR 0007 — Fidelidade: cashback e níveis (Fase 6a)

- **Status:** aceita
- **Data:** 2026-11-19

## Contexto

O cashback é **passivo financeiro** da loja: cada real distribuído é dívida em mercadoria. Por isso o modelo precisa
ser auditável (de onde veio cada centavo), à prova de retry (crédito duplicado é dinheiro dado de graça) e à prova de
concorrência (o mesmo saldo gasto em dois pedidos).

## Decisões

1. **Política de desconto como função pura** (`DiscountPolicy.Resolve`), escrita em TDD com os 13 casos do
   `loyalty-policy.spec.ts`: `best_of` (empate → cupom), teto de desconto total (corta o nível primeiro), frete grátis,
   cashback com piso de resgate e teto por pedido (`floor`). Níveis também puros (`LoyaltyTiers.Progress`): requisitos
   **conjuntivos**, último nível cumprido na ordem da lista, progresso pelo requisito **mais atrasado**.
2. **Razão append-only** (`loyalty_entries`). Créditos são **lotes** com `remaining` e validade; débitos não têm saldo.
   Estorno é linha nova de sinal contrário, nunca edição. O saldo na conta é cache, recalculável pelos lotes.
3. **Resgate consome o lote que vence primeiro**: o cliente nunca perde saldo que poderia ter usado.
4. **Idempotência em duas camadas**: `dedupeKey` derivada do fato (`cashback:earn:{pedido}`) com índice único por loja,
   e marcadores no pedido (`loyalty_accrued_at`, `loyalty_reversed_at`) gravados na MESMA transação do crédito.
5. **Carteira = e-mail normalizado na loja** (comprar sem login também acumula). **Resgate exige sessão**, e a carteira
   debitada é a do **e-mail do token**, nunca a digitada no checkout. Digitar o e-mail de outra pessoa não gasta o
   saldo dela (teste).
6. **Resgate dentro da transação do checkout**, com trava da conta (`FOR UPDATE`). Se o pedido não for gravado, o
   saldo não sai. Seis checkouts simultâneos com o saldo inteiro: só um usa (teste).
7. **Acúmulo na entrega e devolução no cancelamento via outbox** (`OrderStatusChanged`). Os dois lados do mesmo fato
   ficam no mesmo handler. A devolução acontece mesmo se o programa for desligado depois: o saldo era do cliente.
8. **Expiração**: o resgate já ignora lote vencido; um job (mesmo desenho do job de reservas: orientado a trabalho,
   uma conta por escopo, trava) zera os lotes e registra `expired` no razão, para saldo e passivo ficarem exatos.
9. **RN-34**: o cashback pode quitar no máximo 90% do pedido (configuração validada no domínio e com `CHECK` no banco).
   PIX de R$ 0,00 é cobrança inválida.

## Lição: identity resolution do EF pode anular uma trava pessimista

O teste de concorrência falhou na primeira versão: **quatro** checkouts gastaram o mesmo saldo. A cotação (antes da
transação) lia a conta **rastreada**. Depois do `SELECT ... FOR UPDATE`, a consulta devolvia a MESMA instância em
memória, porque o EF não sobrescreve entidade já rastreada. A trava existia, mas o código lia o saldo antigo.
Correção: leituras fora da trava são `AsNoTracking`. Regra geral: **num DbContext que vai travar uma linha, não
carregue a mesma entidade rastreada antes da trava.** Os outros fluxos com trava (estoque, reservas) foram revisados
e já travam antes de ler.

## Paridade completa (2026-12-12)

O que ficou no backlog entrou, com o mesmo comportamento do Nest:

- **Pontos**: segunda moeda do MESMO razão (`loyalty_entries.currency`), com lotes, validade (0 = não expira), expiração
  pelo job e saída do programa. Ganhos na entrega (`pointsPerBrl` por real de mercadoria paga, para baixo) e na
  **aprovação** de avaliação (tabela por esforço: texto, texto longo, foto). Resgate de pontos não existe no Nest
  (`pointsRedemptionValue` não é chamado): aqui também não. Ajuste manual aceita `kind: points`.
- **Adesão exigida** (`requireOptIn`, ligada por padrão): sem aceite, a conta existe mas não acumula, não tem
  desconto de nível nem resgate. O pedido só é marcado como acumulado quando a compra de fato entra nos totais.
- **Cashback por categoria** (`cashbackByCategory`): a dedução do pedido é rateada por item (sobra da divisão sai do
  maior item) e cada linha usa o percentual da sua categoria. A base de pontos é a mesma.
- **Cancelamento**: além de devolver o cashback usado, retira o que sobrou dos lotes que o pedido gerou e desfaz a
  contribuição aos totais, reavaliando o nível (quem subiu por ele desce).
- **Configuração inteira do contrato**: indicação (`referralPoints`, `referralInviteePercent`: só configuração, como no
  Nest, que não credita nem dá o desconto) e réguas de cupom automático (`automation`).
- **ETL**: programa completo, carteiras e o razão inteiro. Chaves de pedido (`cashback:earn:<ObjectId>`) passam a
  apontar para o id novo do pedido, e o pedido leva `loyaltyAccountId`/`loyaltyAccruedAt`, para o cancelamento de um
  pedido migrado achar o lote que ele gerou.

## Réguas de relacionamento e e-mails (2026-12-12)

`LoyaltyOutreachJob` (a cada 15 min, todas as lojas ativas) só MARCA o fato e levanta um evento de domínio na mesma
transação; o e-mail sai pela outbox (retentativa, sem envio em dobro).

| Régua | Gatilho | Marcador | Cupom pessoal |
|---|---|---|---|
| Lembrete de pagamento | pedido pendente há 1 h, ainda pagável | `orders.recovery_email_sent_at` | `VOLTE…` se `abandonedCartPercent > 0` |
| Convite para avaliar | entregue há 7 dias | `orders.review_invite_sent_at` | — (menciona os pontos da tabela) |
| Nível alcançado | promoção na entrega (`LoyaltyTierReached`) | o próprio evento | — (só se o nível tiver benefício) |
| Saldo a vencer | lotes de cashback vencendo em até 7 dias, soma ≥ mínimo de resgate | `loyalty_entries.expiry_warned_at` | — |
| Reativação | sem compra há `winBackAfterDays` | `loyalty_accounts.win_back_sent_at` (nova compra reabre) | `SAUDADE…` (obrigatório) |
| Datas do CRM | lembrete ativo a `occasionReminderDays` da data | `customer_reminders.reminded_for` | `DATA…` se `occasionPercent > 0` |

- Marketing (tudo menos o lembrete de pagamento) só para quem aderiu e só entre 8 h e 20 h no fuso da loja.
- Cupom pessoal: só para o e-mail, uso único, com validade, preso a `maxTotalDiscountPercent`, reaproveitado enquanto vivo.
- O token de acompanhamento só existe em hash. Os links do e-mail levam um token PRÓPRIO (`orders.link_token_hash`), com o
  mesmo alcance do link do Nest (ver e avaliar o pedido); apagado na anonimização.
- Diferenças: o Nest lembra o pagamento às 3 h e nunca cancela; aqui o pedido é cancelado às 3 h, então o lembrete sai em 1 h.
  O Nest usa janelas de um dia nos crons; aqui os marcadores garantem "uma vez por fato" mesmo com o job parado.
- ETL: `deliveredAt`, `recoveryEmailSentAt`, `reviewInviteSentAt` e a origem dos cupons (`ruleType`, `autoGenerated`) vêm do Nest.

## Diferenças conscientes em relação ao Nest

| Item | Nest | .NET |
|---|---|---|
| Idempotência do acúmulo | escrita condicional em `loyaltyAccruedAt` | marcador no pedido + índice único da `dedupeKey` |
| Saldo do cliente em `/me` | saldo gravado | saldo **utilizável agora** (lote vencido não conta, mesmo antes do job) |
| Cashback que quita o pedido | até 100% | até 90% (RN-34: PIX de R$ 0,00 é cobrança inválida) |

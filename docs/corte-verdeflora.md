# Checklist de corte: VerdeFlora (`verdeflora-buques`)

Específico da primeira loja. O procedimento geral e os porquês estão em [migracao.md](migracao.md) e na
[ADR 0016](adr/0016-migracao-por-loja.md). Nada deste checklist foi executado em produção: só o ensaio
(`--dry-run`) rodou na VPS.

## O que o ensaio na VPS mostrou

| Quando | Imagem | Resultado |
|---|---|---|
| 11/12/2026 (manhã) | `bc3677f` | elegível; 3 produtos de exemplo, 0 pedidos |
| 11/12/2026 (noite) | `9538940` | **bloqueado por 1 caixa do PDV aberto** (aberto às 11:16, sem movimentos). Conferência toda OK: 32 produtos, 14 vídeos, 2794 unidades em estoque, 1 usuário, 0 pedidos e 0 clientes |

Depois do ensaio da noite: o ETL passou a importar caixas (abertos continuam abertos) e a configuração de
fidelidade; o BFF passou a aceitar o id UUID da loja migrada no upload de foto e vídeo (flora-lis-site #43, já em
produção). Sem domínio próprio, o único host é `verdeflora-buques.floruna.com.br`. A loja não usa Mercado Pago
(`paymentGateway: none`, PIX manual), então o passo 8 não se aplica.

Os 29 produtos importados da mídia têm fotos e vídeos em `/uploads/6b1b5449c14141b41a69af98/...` (prefixo do
ObjectId). Esses caminhos continuam servidos pelo site; os uploads novos, depois do corte, vão para o prefixo do
UUID da loja.

## Decisões que dependem do dono (antes do corte)

1. **Cortesia do plano Completo (resolvida).** No Nest a loja tem teste de cortesia do plano `complete` até
   11/03/2027 (`trialPlan`). O .NET passou a ter `Tenant.TrialPlan` e o ETL o restaura: a cortesia vale até o fim
   do teste e depois a loja volta ao Grátis, como no Nest. O relatório avisa "Cortesia do plano Complete
   preservada". Confira no ensaio final e, depois do corte, em `GET /tenants/me` (`effectivePlan`).
2. **Domínio próprio.** Confirme no Mongo se a loja tem `customDomain`. Se tiver, os DOIS hosts (subdomínio e
   domínio próprio) entram em `DOTNET_TENANT_HOSTS`.
3. **Janela.** Equipe e clientes terão de entrar de novo (o token do Nest carrega o `tenantId` do Mongo).

## Pré-requisitos

- [ ] PR do ETL mergeado e deploy da API .NET concluído (a imagem na VPS contém o ETL corrigido).
- [ ] Ensaio repetido com a imagem nova: `--dry-run` sem bloqueio e conferência toda OK.
- [ ] Backup do Postgres .NET recente (`backup` roda a cada 6 h; confira o último arquivo).
- [ ] Decisões acima tomadas e deploy com `TrialPlan` concluído (migration `TenantTrialPlan` aplicada).

## Passos

Todos os comandos na VPS (`ssh deploy@2.24.31.169`). Só mexa em `~/floruna-dotnet` e no `web` do flora-lis.

1. **Aviso** à cliente: janela curta, todos precisarão entrar de novo.
2. **Congelar escrita no Nest da loja** e confirmar zero pedido pendente. Hoje não há pedidos; mesmo assim
   rode o ensaio logo antes: ele recusa sozinho se aparecer pendente.
3. **Ensaio final** (runbook de [migracao.md](migracao.md), com `--tenant verdeflora-buques --dry-run`). Sem
   bloqueios e conferência OK.
4. **ETL de verdade:** o mesmo comando SEM `--dry-run`. Guarde o relatório (fora do repositório, sem segredos).
   Se algo falhar, o ETL desfaz tudo (uma transação).
5. **Verificar no banco** (somente leitura):
   `docker compose -f docker-compose.prod.yml exec db psql -U floruna -c "select slug, plan from tenants"`
   e contagem de `products` da loja.
6. **Virar a chave no BFF.** No `~/flora-lis/.env` acrescente (sem apagar o que já existe):
   `DOTNET_API_URL=http://floruna-api:4000/api/v1` e `DOTNET_TENANT_HOSTS=<hosts da VerdeFlora>`
   (subdomínio, e o domínio próprio se houver). Reinicie SÓ o `web` do flora-lis.
7. **Fumaça** (pelo host da loja): vitrine lista os 3 produtos; login da dona com a senha de sempre; painel
   abre; um pedido de teste por PIX; conferir estoque baixando.
8. **Mercado Pago:** se a loja usa o gateway, cadastre a URL de notificação nova para pagamentos novos (o ETL
   recifra o token, mas o webhook precisa apontar para o .NET). Sem pedidos antigos, não há estorno tardio
   para o Nest.
9. **Reabrir** a loja e avisar a cliente.

## Rollback

| Quando | Como |
|---|---|
| Antes do passo 6 | Nada a desfazer no BFF. Para refazer o ETL: `--replace` (apaga só a loja no Postgres .NET). O Mongo nunca é alterado. |
| Passos 6 a 8 (fumaça falhou) | Tire os hosts de `DOTNET_TENANT_HOSTS` e reinicie o `web`. Tráfego volta ao Nest; o Mongo está intacto. O que foi gravado no .NET (pedido de teste) é descartado. |
| Depois de reaberta e com pedidos reais no .NET | Reverter perde esses pedidos (não há ETL reverso). Por isso a fumaça do passo 7 é obrigatória e a janela de reversão é curta. |

## Depois do corte

- Mantenha o Nest no ar (somente leitura para a loja) por ~30 dias.
- Imagens: as URLs dos produtos são caminhos relativos (`/images/products/...`) servidos pelo site Next.js, que
  continua o mesmo: nada a migrar.
- Acompanhe os logs da `floruna-api` nas primeiras horas.

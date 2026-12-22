# Plano para ligar a nota fiscal

Preços e recursos lidos nos sites dos provedores em 22/12/2026. Confirme antes de contratar.

## Decisão recomendada

Usar um provedor pré-pago, sem mensalidade, atrás de `IFiscalProvider`. Primeira opção: **DotCompany**, a R$ 0,04 por nota
autorizada, sujeita a passar na homologação descrita na etapa 1. O pedido nunca depende do provedor: se ele cair, a venda segue
e a nota fica na fila.

| Opção | Preço publicado | Várias lojas (CNPJs) | O que pesa |
|---|---|---|---|
| **DotCompany** | R$ 0,04 por nota autorizada; cancelamento R$ 0,04; sem mensalidade; crédito não vence; 200 créditos (R$ 2) de teste | sem taxa por CNPJ publicada | recusa não é cobrada; cobre IBS/CBS por item; sem SLA nem número de clientes no site; NF-e e NFC-e sem contingência |
| Fiscal Contora | R$ 0 com 500 eventos/mês; excedente R$ 0,20; R$ 179/mês com 10.000 | ilimitados | recusa também gasta evento; não informa IBS/CBS nem a empresa responsável |
| notas.dev | R$ 0,10 por nota autorizada | não informado | NF-e e NFC-e em beta |
| Brasil NFe | R$ 49,90/mês por CNPJ, notas ilimitadas | paga por loja | no ar desde 2019; bom para loja com muito volume |
| Notaas | R$ 249/mês com 2.000 notas | ilimitados nesse plano | declara IBS/CBS |
| Focus NFe | R$ 62,90/mês (1 CNPJ, 500 NFC-e + 100 NF-e); R$ 657,90/mês com CNPJs ilimitados | plano maior | marca estabelecida; plano B se o barato falhar |
| DFe.NET (SEFAZ direto) | R$ 0 por nota | ilimitados | biblioteca LGPL; nós cuidamos de certificado, contingência e mudança de regra; IBS/CBS "parcial" |

Custo com 10 lojas e 200 notas por loja no mês (2.000 notas): DotCompany R$ 80; Notaas R$ 249; Brasil NFe R$ 499;
Focus Retail+ R$ 657,90. O SEFAZ direto zera o custo por nota, mas o trabalho de manter não compensa nesse volume.

Fora do provedor, cada loja paga o próprio certificado A1 e o contador.

## O que já existe

Perfil fiscal cifrado, tributação por produto, fila com repetição, emissão automática no pagamento, escolha no PDV, cancelamento,
exportação mensal e telas. Nesta mudança entraram:

- formas de pagamento, frete, taxa do cartão e cashback nos dados da nota (antes os itens não fechavam com o total);
- recusa não é mais reenviada sozinha até 10 vezes; falha de rede continua se repetindo;
- chave de idempotência igual nas repetições (não sai segunda nota) e nova só depois de uma recusa;
- variáveis `FISCAL_PROVIDER_URL` e `FISCAL_PROVIDER_TOKEN` no deploy.

## Etapas

### 1. Adaptador do provedor e homologação (não precisa da VPS)
- Criar a conta e uma chave de teste (`dc_test_`).
- Escrever `DotCompanyFiscalProvider`: cadastrar o emissor com o A1 (`POST /emitters`, multipart), gravar CSC e endereço
  (`PUT /emitters/{ref}/fiscal-profile`), emitir (`POST /nfce` e `/nfe`), cancelar (`POST /nfe/cancelar`), baixar DANFE e XML.
- Testes com respostas gravadas e uma rodada real em homologação, inclusive recusa, demora e queda no meio da emissão.
- **Critério para seguir:** autorizar, cancelar e baixar o XML em homologação com o CNPJ de uma loja real. Se falhar, trocar só
  o adaptador.

### 2. NFC-e no balcão (primeira entrega)
É o caso mais simples: venda presencial, CPF opcional, sem frete.
- Mostrar o DANFE para impressão de 80 mm depois da venda.
- Guardar o XML autorizado no nosso armazenamento, não só o link do provedor.

### 3. NF-e nos pedidos online
A NFC-e da DotCompany só aceita venda presencial e recusa frete. Hoje o pedido online usa o tipo padrão da loja (NFC-e), então:
- pedido online passa a pedir NF-e;
- o checkout pede CPF ou CNPJ (hoje só pede no frete nacional);
- o endereço ganha o código IBGE do município;
- confirmar com o contador CFOP para outro estado, frete, taxa do cartão e cashback na nota;
- presente: decidir quem é o destinatário, o comprador ou quem recebe as flores.

### 4. Produção, uma loja piloto
- VPS no ar, `.env` com o token, A1 e CSC de produção da loja, tributação dos produtos conferida pelo contador.
- Emitir poucas notas reais, conferir no portal da SEFAZ e cancelar uma.
- Alerta para nota recusada e para saldo de crédito baixo no provedor.

### 5. Depois do piloto
Carta de correção, inutilização de número, devolução e contingência.

## Decisões do dono e do contador

1. Aceitar um provedor barato e pouco conhecido, que vai receber o certificado A1 das lojas, ou pagar mais por um conhecido.
2. Quem paga a nota: incluída no plano Completo ou cobrada à parte. A R$ 0,04, incluir com um limite mensal é o mais simples.
3. Contador: regime, NCM, CFOP, CSOSN e a obrigação de IBS/CBS para cada loja.

## Fontes

[DotCompany](https://dotcompany.com.br/api) e [preços](https://app.dotcompany.com.br/publico/api-pricing/) ·
[Fiscal Contora](https://fiscal.contora.com.br/planos) · [notas.dev](https://notas.dev/precos) ·
[Brasil NFe](https://www.brasilnfe.com.br/) · [Notaas](https://www.notaas.com.br/) ·
[Focus NFe](https://focusnfe.com.br/precos/) · [DFe.NET](https://github.com/ZeusAutomacao/DFe.NET) ·
[Guia da NFC-e da DotCompany](https://app.dotcompany.com.br/developer/guias/fiscal-nfce.md)

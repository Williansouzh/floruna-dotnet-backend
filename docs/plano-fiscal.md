# Plano para ligar a nota fiscal

Preços e recursos lidos nos sites dos provedores em 22/12/2026. Confirme antes de contratar.

## Decisão

O dono escolheu o **notas.dev** em 22/12/2026, para balcão e pedido online: R$ 0,10 por nota autorizada, sem mensalidade, homologação
grátis, atrás de `IFiscalProvider`. O pedido nunca depende do provedor: se ele cair, a venda segue e a nota fica na fila.

Por que não a DotCompany (primeira escolha, adaptador no histórico do PR #35): a NF-e dela só sai como venda presencial.

Riscos aceitos, a rever antes do piloto:
- NF-e e NFC-e estão **em beta** desde 18/11/2026, sem contingência: com a SEFAZ fora, a nota espera na fila.
- Os termos não dizem qual empresa opera o serviço, e ele vai guardar o A1 e a senha das lojas. **Pedir razão social e CNPJ ao suporte
  antes de enviar o certificado de uma loja real.**
- Até 50 empresas por conta; mais que isso, só pelo suporte.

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
- variáveis do provedor no deploy: basta `FISCAL_PROVIDER_TOKEN`; `FISCAL_PROVIDER` já vem como `notasdev`.

## Etapas

### 1. Adaptador do provedor e homologação (não precisa da VPS)
Feito: `NotasDevFiscalProvider` cadastra a loja (empresa, certificado, inscrição, regime, CSC), emite NFC-e do balcão, resolve nota
pendente, cancela e baixa XML e PDF. Foi testado só contra respostas no formato do OpenAPI deles, **sem nenhuma chamada real**.

Falta:
- criar a conta e uma chave **de produção, multi-empresa, com escopo `onboarding`**: a chave de teste deles (`nmcp_test_`) não emite nota
  de produto. O ambiente vai em cada nota, e o padrão do perfil da loja é homologação;
- confirmar que a conta tem nota de produto liberada (erro `dfe_indisponivel` = pedir ao suporte);
- com o A1 e o CSC de homologação de uma loja real: autorizar, recusar, cancelar, baixar XML e PDF;
- conferir o endereço do emitente, que eles leem da Receita e não do nosso perfil.

Roteiro pronto (`NotasDevHomologacaoTests`): emite NFC-e e NF-e em homologação, repete o envio para provar que não sai segunda nota, baixa
XML e PDF, cancela e testa uma recusa. **Envia o certificado da loja ao notas.dev**: só rodar depois de saber quem opera o serviço. Pasta
fora do repositório, com permissão só do dono (`chmod 700`):

| Arquivo | Conteúdo |
|---|---|
| `notasdev.token` | chave da API |
| `certificado.pfx`, `certificado.senha` | A1 da loja e a senha |
| `csc-homologacao.token` | CSC de homologação |
| `loja.json` | `cnpj`, `razaoSocial`, `inscricaoEstadual`, `regime` (`simples` ou `mei`), `cscId`, `rua`, `numero`, `bairro`, `cidade`, `uf`, `cep` (CNPJ e CEP só com números) |

```bash
FLORUNA_HOMOLOGACAO_DIR=~/.config/floruna dotnet test tests/Floruna.Api.IntegrationTests \
  --filter "FullyQualifiedName~NotasDevHomologacao" --logger "console;verbosity=detailed"
```

Só atende Simples Nacional e MEI: o regime normal exige alíquotas que o cadastro de produtos não tem.

### 2. NFC-e no balcão (primeira entrega)
É o caso mais simples: venda presencial, CPF opcional, sem frete.
- Feito: loja que já emitia em outro sistema informa a série e o próximo número no perfil fiscal (NFC-e e NF-e). Vai no
  `PUT /v1/emitente` (campo `series`), só em produção. Em branco, o provedor numera sozinho. **Conferir com o contador ou no sistema
  antigo antes da primeira nota**: número repetido é recusado pela SEFAZ. A conferir na homologação: reenviar o mesmo número depois de
  emitir não pode voltar a contagem (a documentação o chama de piso).
- Venda com CNPJ do comprador pede NF-e e é recusada com explicação até a etapa 3.
- Feito: o recibo do balcão espera a autorização e abre o cupom do provedor (PDF com QR Code) para imprimir. Falta conferir a
  largura numa impressora de 80 mm: a documentação deles diz "layout padrão do cupom", sem a medida.
- Feito: o XML autorizado fica na tabela `fiscal_xmls` e entra no backup do banco. O painel baixa o de cada nota ou o zip do mês,
  com as canceladas à parte e um `FALTANDO.txt` quando algum ainda não chegou.

### 3. NF-e nos pedidos online
Feito e **desligado** (`FISCAL_ONLINE_ORDERS=false`): entrega paga pede NF-e (`presenca: 2`), o checkout pede o CPF ou CNPJ de quem
compra, e o código IBGE sai de uma tabela embutida (`municipios-ibge.tsv`). Desligado, o checkout não pede nem guarda o documento.

O código assume estas regras, **a confirmar com o contador antes de ligar em produção**:
- presente: o destinatário é quem compra, com o endereço da entrega;
- taxa de entrega vai como frete, com `modalidade_frete` 0 (por conta da loja);
- taxa do cartão vai como outras despesas, e cashback como forma de pagamento;
- comprador é sempre consumidor final não contribuinte, mesmo com CNPJ.

Recusado com o motivo na tela, até haver regra:
- entrega em outro estado (o CFOP do produto é o de venda dentro do estado);
- retirada na loja (falta o endereço do comprador);
- nota com CNPJ no balcão (faltam nome e endereço);
- pedido feito antes de ligar a opção, porque não tem o documento.

Cancelamento: NFC-e até 30 minutos e NF-e até 24 horas depois da autorização, os tetos nacionais (Ajustes SINIEF 19/16 e 07/05). A NF-e
não é cancelada depois que o pedido sai para entrega. **A confirmar com o contador:** o prazo do estado da loja, que pode ser menor; nesse
caso a SEFAZ recusa e o motivo aparece no pedido. O XML do cancelamento é guardado e vai no zip mensal, na pasta `canceladas`.

### 4. Produção, uma loja piloto
- VPS no ar, `.env` com o token, A1 e CSC de produção da loja, tributação dos produtos conferida pelo contador.
- Emitir poucas notas reais, conferir no portal da SEFAZ e cancelar uma.
- Feito: nota recusada avisa os e-mails de alerta das configurações da loja (sem e-mail cadastrado, só aparece no pedido).
- Feito: o crédito do notas.dev é conferido a cada 6 horas; com menos de 100 notas, vira aviso nos logs do painel da plataforma. Não há
  envio por e-mail: é preciso olhar o painel.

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

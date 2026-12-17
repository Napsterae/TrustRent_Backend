# Registo da revisão jurídica do processo de assinatura

**Estado em 17 de dezembro de 2026** · Parecer pendente. Preencher antes da disponibilização a clientes em Portugal. Identificar a versão da minuta, o prestador, a versão da aplicação e o texto apresentado no momento de assinar.

| Decisão | O que o advogado deve validar | Conclusão e condições |
|---|---|---|
| Arrendamento urbano | Forma escrita, autoria, intenção e aceitação da versão final pelos outorgantes | Pendente |
| Fiança | Declaração expressa, poderes, limite global, data final, exclusões, forma exigida e situação do fiador convidado | Pendente |
| Convenção sobre prova | Comunicação prévia e aceitação da cláusula sem limitar o direito de contestar nem impor indevidamente o ónus da prova | Pendente |
| Diálogo do Documenso | Afirmação de equivalência à assinatura manuscrita, idioma apresentado e possibilidade de corrigir a mensagem | Pendente |
| Privacidade | Acesso à minuta por ligação antes do segundo código, validação por correio eletrónico, dados constantes do comprovativo, consulta pública por impressão digital e tratamento de endereços IP | Pendente |
| Conservação | Acesso após caducidade do convite, cópia independente para cada interveniente, preservação das chaves de leitura, conservação dos ficheiros e prova após caducidade dos certificados | Pendente |
| Contestação | Resposta a uma assinatura não reconhecida, preservação do original e dos registos, disponibilização de prova e requisitos para cobrança ou despejo | Pendente |

## Texto e decisões a validar · documenso-v2

**Estado da proposta em 17 de dezembro de 2026** · Aguarda parecer. Aplica-se a contratos gerados pela WeKaza. A confirmação de gestão sem contrato gerado não inclui esta convenção nem constitui fiança.

### Redação da minuta na secção «Assinaturas»

**Convenção sobre assinatura eletrónica e valor probatório**

> As partes acordam expressamente na utilização da assinatura eletrónica disponibilizada através da plataforma WeKaza para a celebração do presente contrato, reconhecendo este método como manifestação da sua vontade de contratar e aceitando os respetivos registos eletrónicos como meios de prova da autoria, integridade e celebração do contrato, nos termos do artigo 3.º, n.º 9, do Decreto-Lei n.º 12/2021, de 9 de fevereiro, sem prejuízo dos direitos legalmente reconhecidos a cada uma das partes.

> Quem assina via Documenso aceita esta versão e mantém, quanto aos registos, o direito de os contestar. Pode guardar o PDF e o comprovativo. O selo não constitui uma assinatura eletrónica qualificada pessoal.

### Aceitação prévia no sítio e na aplicação móvel

Antes de abrir o Documenso, cada interveniente, incluindo o fiador convidado, recebe o texto integral da convenção e assinala separadamente duas opções, inicialmente desmarcadas.

1. «Aceito usar o Documenso para assinar eletronicamente este contrato. A confirmação do código apenas abre o documento.»
2. «Li e aceito a convenção sobre assinatura eletrónica e valor probatório.»

O ecrã informa ainda que é possível contestar os registos e que a assinatura exige confirmação posterior no Documenso. A aceitação desta convenção não substitui a declaração expressa de fiança nem a assinatura do fiador.

A WeKaza regista, por interveniente e por sessão aberta após a validação do código, a versão, o título, o texto, as duas declarações e respetivas aceitações, a hora UTC de receção da aceitação pelo serviço, a impressão digital SHA-256 da minuta e as referências do pedido e do destinatário. A hora de assinatura provém de um registo distinto do prestador. Não atribuir retroativamente esta aceitação a documentos anteriores.

### Parecer solicitado

- **Arrendamento** — A comunicação prévia e a aceitação separada constituem uma convenção válida nos termos do artigo 3.º, n.os 9 e 10, do Decreto-Lei n.º 12/2021 e do artigo 345.º do Código Civil? Que efeitos podem as partes acordar relativamente à autoria, à integridade e à intenção de contratar? A forma escrita e a subscrição estão salvaguardadas?
- **Fiança** — Avaliar autonomamente o artigo 628.º do Código Civil. São suficientes a aceitação prévia e a assinatura da declaração expressa com limite global e data final, incluindo quando o fiador acede por convite? Exigir outra verificação ou assinatura?
- **Impugnação e informação** — A redação preserva o direito de contestar e as regras do ónus da prova? Pode o prestador afirmar que existe equivalência à assinatura manuscrita neste contexto? Validar ou substituir essa mensagem antes da disponibilização ao público.
- **Transição** — Como proceder com minutas anteriores e pedidos parcialmente assinados? Definir quando é necessário recolher nova aceitação ou emitir outra minuta sem alterar originais nem suprir declarações em falta.

Registar decisões separadas sobre a minuta, os dois textos de aceitação, a fiança e a mensagem do prestador, com data e versão aprovadas.

### Ensaio local de 17 de dezembro de 2026

Quatro intervenientes fictícios, incluindo um fiador convidado, concluíram a assinatura no Documenso local. A minuta e o PDF final continham o texto da convenção acima. O comprovativo distinguia as quatro aceitações da versão `documenso-v2` das assinaturas. O ensaio forneceu as aceitações diretamente ao serviço. Os testes de interface verificaram separadamente os controlos de aceitação. Falta validar o percurso completo no ambiente de pré-produção. O ensaio técnico não substitui o parecer jurídico.

## Elementos a apresentar

Usar uma minuta fictícia com dois intervenientes e outra com coarrendatário e fiador. Mostrar a confirmação na WeKaza, a ligação, o pedido do código por correio eletrónico e o aviso do prestador. Demonstrar os dois percursos quando ambos os códigos chegam à mesma caixa de correio e quando são usados canais diferentes. Mostrar o PDF final, o comprovativo separado, os avisos enviados e um exemplo anonimizado dos eventos. Explicar que o serviço aplica uma assinatura criptográfica ao ficheiro completo. O certificado autoassinado não atribui uma assinatura qualificada a cada pessoa.

## Referências para a análise

- [Código Civil, artigos 1069.º](https://diariodarepublica.pt/dr/legislacao-consolidada/decreto-lei/1966-34509075-122540646), [628.º](https://diariodarepublica.pt/dr/legislacao-consolidada/decreto-lei/1966-34509075-49827475) e [345.º](https://diariodarepublica.pt/dr/legislacao-consolidada/decreto-lei/1966-34509075-49793075).
- [Decreto-Lei n.º 12/2021, artigo 3.º](https://diariodarepublica.pt/dr/detalhe/decreto-lei/12-2021-156848060), em particular os n.os 1, 2, 9 e 10.
- [Regulamento eIDAS, artigos 25.º, 35.º e 41.º](https://eur-lex.europa.eu/eli/reg/2014/910/2024-10-18/por).

Registar a data do parecer e as alterações necessárias em cada ponto. Guardar o parecer e os documentos confidenciais em local de acesso restrito. Não incluir dados de clientes, códigos, chaves ou convites neste ficheiro.

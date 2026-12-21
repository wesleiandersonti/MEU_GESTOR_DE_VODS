# CentralHub — integração do Meu Gestor de VODs

A integração é opcional, sem endereço ou credencial embutidos. O aplicativo continua
usando suas pastas de download, histórico e banco local como antes. Os serviços
CentralHub permanecem externos ao Windows.

1. Abra o menu **CentralHub**. Informe a origem HTTPS do seu servidor, incluindo
   a porta, se necessário, e a credencial exclusiva de escrita do catálogo.
2. Se já realizou o piloto nesta conta Windows, use **Importar conexão já homologada**.
   Confira o destino apresentado antes de confirmar. O aplicativo valida o resumo
   do catálogo e salva origem e credencial à mesma proteção DPAPI (usuário atual).
   Os arquivos antigos não são apagados.
3. Carregue uma lista de fontes autorizadas e execute o IPTV Checker.
4. Selecione os itens e clique em **Enviar para CentralHub**. Confirme a quantidade
   e o destino. Somente ONLINE, testados e classificados LIVE/VOD entram no lote.
   A VM deve qualificar áudio/vídeo independentemente.
5. **Remover OFFLINE** remove itens reprovados da lista atual, inclusive filtros
   ocultos; não altera o banco local, exportações ou catálogo remoto.
6. Em caso de falha/cancelamento de envio, continue os lotes pendentes na mesma
   sessão. Fechar o aplicativo descarta o plano em memória, não as confirmações
   já processadas pelo servidor.

A credencial permanece no perfil Windows e não faz parte de instalador ou código.
A validação normal de certificado e revogação HTTPS permanece habilitada. Não
desabilite essa verificação para contornar problemas de certificado.

## Candidato de release

Valide a compilação, os testes sintéticos e a instalação Windows em um ambiente de
teste antes de publicar. Não sincronize listas reais automaticamente. Os manifests
da branch de release só devem chegar à branch consumida pelos atualizadores depois
que o instalador correspondente existir e seu SHA-256 tiver sido registrado.

## Classificação manual (v1.0.79)

Para um link HLS individual que permaneça **Não classificado**, marque o item
e use **Classificar Selecionados**. Confirme LIVE ou VOD apenas se souber qual
tipo de conteúdo o endereço representa. Também é possível marcar explicitamente
Não classificado ou restaurar a inferência automática. Para vários itens, a
aplicação exige uma confirmação adicional e afeta apenas os marcados e visíveis.

A classificação manual vale para a lista atualmente carregada; não altera a URL,
o status do checker, a lista de origem ou o banco de dados. Após carregar uma nova
lista, a inferência automática será usada novamente. O envio mantém a exigência
de link testado ONLINE e tipo LIVE/VOD; uma classificação manual nunca torna
um link OFFLINE, não testado ou em verificação elegível. A confirmação audiovisual
na VM continua independente.

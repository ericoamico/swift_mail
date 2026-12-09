# Acessibilidade

O SwiftMail foi projetado para uso completo **somente pelo teclado** e com **leitores de tela**
(NVDA, Narrador, JAWS) por meio do UI Automation do WPF.

## O que foi implementado

- Todos os campos, botões, listas e árvores têm nome acessível (`AutomationProperties.Name`) e rótulos
  com tecla de acesso (`_Para`, `_Assunto`, …) ligados ao campo (`Label.Target`).
- Linhas da lista de mensagens são lidas como texto completo, sem depender de cor ou ícone:
  "Não lida, sinalizada, de Ana, Assunto, quarta-feira, 9 de dezembro de 2026, 10:30, com anexo".
- Pastas anunciam a quantidade de não lidas; contas anunciam o estado (conectada, offline, requer login).
- Eventos importantes (mensagem enviada, falha no envio, sincronização concluída, resultados de pesquisa,
  novas mensagens) são anunciados por região dinâmica (`LiveSetting`) e `RaiseNotificationEvent`
  (Windows 10 1709+), sem mover o foco.
- Ordem de tabulação lógica; foco inicial definido em cada janela; ao trocar de etapa no assistente de conta,
  o foco vai para o primeiro campo da etapa.
- Erros de validação aparecem em texto (não só em cor) e são anunciados.
- Autocompletar de endereços: setas navegam, Enter/Tab aceitam, Esc fecha; a sugestão atual é anunciada.
- Ao abrir uma mensagem (Enter ou duplo clique) o foco vai direto para o corpo — a visualização HTML, assim que
  termina de carregar (o NVDA começa a ler no modo de navegação), ou o texto simples. Shift+Tab volta aos cabeçalhos.
- Leitor de mensagens: cabeçalhos em campos somente leitura navegáveis; corpo HTML no WebView2
  (o NVDA usa o modo de navegação do documento) ou, se preferir, sempre em texto simples
  (Configurações → Privacidade).
- Respeita o tema de alto contraste e as cores do sistema (estilos usam `SystemColors`).
- Sem limite de tempo em diálogos; nenhuma informação apenas sonora ou visual.

## Atalhos padrão (configuráveis em Configurações → Atalhos)

| Ação | Atalho |
|---|---|
| Caixa de entrada / Enviados / Rascunhos / Arquivados | Ctrl+1 / Ctrl+2 / Ctrl+3 / Ctrl+4 |
| Contatos | Ctrl+5 |
| Novo e-mail | Ctrl+N |
| Responder / Responder a todos / Encaminhar | Ctrl+R / Ctrl+Shift+R / Ctrl+F |
| Pesquisa global | Ctrl+K |
| Arquivar | Ctrl+Shift+A |
| Sincronizar | F5 |
| Marcar como lida/não lida | Ctrl+Q |
| Sinalizar | Ctrl+Shift+G |
| Mover para pasta | Ctrl+Shift+V |
| Ir para pastas / lista de mensagens | Ctrl+Shift+F / Ctrl+Shift+L |
| Abrir / Excluir / Voltar (na lista) | Enter / Delete / Esc |
| Enviar / Salvar rascunho (composição) | Ctrl+Enter / Ctrl+S |

F6 / Shift+F6 alternam entre as áreas principais (pesquisa, pastas, lista ou contatos, leitura). F1 lista os atalhos. Alt abre o menu.

## Testes realizados e limitações

- **Automatizado**: testes WPF (somente Windows, executados no GitHub Actions) verificam que os campos da
  janela de composição têm nome acessível, que todos os atalhos são válidos e que o texto acessível das
  mensagens informa lida/não lida, sinalização e anexos.
- **Não testado com o NVDA nem com outro leitor de tela real.** O desenvolvimento ocorreu em ambiente
  Linux sem Windows interativo, portanto a experiência com NVDA/JAWS/Narrador **não foi verificada
  manualmente**. Recomenda-se um teste manual com NVDA (modo de foco e de navegação) e com o
  Accessibility Insights for Windows antes de uma distribuição ampla. Relate problemas como issues.

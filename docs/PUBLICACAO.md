# Publicação, releases e atualização automática

## Executável único

```bash
dotnet publish src/SwiftMail.App -c Release -r win-x64 -p:Version=1.2.3 -o dist
```

Resultado: `dist/SwiftMail.exe`, self-contained (inclui o runtime .NET), arquivo único compactado.
O WebView2 Runtime já vem no Windows 11 e no Windows 10 atualizado; se faltar, mensagens HTML são
exibidas como texto simples (com aviso na barra de status). `win-arm64` também funciona com `-r win-arm64`.

## Workflows (GitHub Actions)

- `.github/workflows/ci.yml` — em todo push/PR:
  - Windows: build, testes unitários, testes WPF e um `dotnet publish` de verificação.
  - Ubuntu: sobe Dovecot + Postfix locais (`tests/integration/setup-mail-servers.sh`, usuários fictícios,
    CA de teste) e executa os testes de integração; falha se algum teste for ignorado.
- `.github/workflows/release.yml` — em todo push para `main`: testa, publica `SwiftMail.exe` com versão
  `1.0.<número da execução>`, gera `SwiftMail.exe.sha256` e cria a release `v1.0.N` usando o `GITHUB_TOKEN`
  (permissão `contents: write`). Nenhum segredo adicional é necessário.

Para mudar a versão maior/menor, edite `version=1.0.${{ github.run_number }}` em `release.yml`.

## Atualização automática no aplicativo

- 20 s após iniciar e depois a cada 12 h (ou Ajuda → Verificar atualizações), o SwiftMail consulta
  `https://api.github.com/repos/ericoamico/swift_mail/releases/latest`, ignorando rascunhos e pré-releases.
- Se a versão for maior, pergunta ao usuário (Atualizar / Lembrar depois / Ignorar esta versão).
- Baixa `SwiftMail.exe` por HTTPS, confere o SHA-256 publicado em `SwiftMail.exe.sha256` e só então
  substitui o executável (renomeando o atual), reiniciando com `--updated`. Falha na verificação = nada é trocado.
- Repositório e nome do arquivo estão em `GitHubUpdateOptions` (`SwiftMail.Infrastructure/Updates`).

**Assinatura de código**: os executáveis não são assinados (não há certificado disponível). O SmartScreen
pode avisar no primeiro uso. Para assinar, adicione um passo `signtool sign` no `release.yml` com o
certificado em *secrets* do repositório antes do cálculo do SHA-256.

## Instalação para o usuário

Ao abrir o `SwiftMail.exe` baixado, o menu Ajuda → *Instalar no computador* copia o executável para
`%LOCALAPPDATA%\Programs\SwiftMail`, cria atalho no menu Iniciar (e opcionalmente na área de trabalho) e
registra em *Aplicativos instalados* (sem administrador). Desinstalação pelo Windows ou `SwiftMail.exe --uninstall`.
Os dados do usuário ficam em `%LOCALAPPDATA%\SwiftMail` e podem ser mantidos ou removidos na desinstalação.

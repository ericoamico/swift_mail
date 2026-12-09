# SwiftMail

Cliente de e-mail IMAP/SMTP para Windows 10/11, focado em velocidade, uso offline e **acessibilidade
por teclado e leitores de tela (NVDA, Narrador, JAWS)**. Escrito em C# / .NET 10 / WPF (MVVM).

Download: [Releases](https://github.com/ericoamico/swift_mail/releases/latest) → `SwiftMail.exe`
(arquivo único, self-contained: não precisa instalar o .NET). O aplicativo se atualiza sozinho.

## Funcionalidades

- Várias contas IMAP/SMTP (sem POP3). Configuração automática: lista de provedores conhecidos,
  Mozilla autoconfig (ISPDB e domínio), Autodiscover, DNS SRV (RFC 6186) e configuração manual.
- OAuth 2.0 com PKCE e redirecionamento em loopback: Google, Microsoft, Yahoo e provedores personalizados.
  As releases podem trazer clientes OAuth prontos (secrets do repositório, veja `docs/PUBLICACAO.md`); o usuário
  também pode usar o próprio cliente. Para quem usa senha, o assistente abre a página de "senha de app" do provedor.
  Senhas e tokens cifrados com DPAPI (por usuário do Windows).
- Sincronização incremental (UIDVALIDITY/UIDNEXT, CONDSTORE quando disponível) e IMAP IDLE na
  Caixa de entrada; corpo e anexos baixados sob demanda; fila offline de operações reenviadas ao reconectar.
- Pastas especiais por SPECIAL-USE (RFC 6154), com nomes conhecidos como alternativa.
- Leitura segura: HTML sanitizado, exibido no WebView2 com scripts desativados, navegação bloqueada e
  imagens remotas bloqueadas por padrão; texto simples como alternativa acessível.
- Composição em texto simples ou HTML, autocompletar de endereços, anexos, responder/encaminhar,
  estados de envio visíveis (Preparando, Enviando, Enviada, Falha).
- Rascunhos salvos automaticamente e sincronizados com a pasta Rascunhos do servidor, com detecção de conflito.
- Contatos (catálogo próprio + endereços usados), importação/exportação CSV e vCard.
- Pesquisa híbrida: índice local SQLite FTS5 + IMAP SEARCH no servidor.
- Atalhos de teclado configuráveis, ícone na bandeja, notificações do Windows, iniciar com o Windows.
- Banco SQLite com migrações versionadas (cópia de segurança automática antes de atualizar o esquema;
  banco de versão mais nova é recusado em vez de corrompido) e backup manual pelo menu.
- TLS obrigatório com validação completa de certificado (inclui revogação); sem downgrade silencioso.
  Servidores com certificado inválido (ex.: autoassinado de rede interna) podem ser aceitos pelo usuário: o
  SwiftMail mostra os detalhes e a impressão digital SHA-256 e passa a aceitar **somente aquele certificado
  naquele servidor e porta**; se o certificado mudar, pergunta de novo. Certificados revogados nunca são aceitos.
  A lista fica em Configurações → Privacidade.
- Logs sem senhas, tokens ou conteúdo de mensagens.

## Estrutura

| Projeto | Conteúdo |
|---|---|
| `src/SwiftMail.Core` | Entidades, enums, interfaces e modelos (sem dependências de UI). |
| `src/SwiftMail.Infrastructure` | IMAP/SMTP (MailKit), SQLite (Dapper), sincronização, OAuth, descoberta, pesquisa, contatos, atualização. |
| `src/SwiftMail.App` | Aplicativo WPF (MVVM), WebView2, bandeja, notificações, integração com o Windows. |
| `tests/SwiftMail.Tests.Unit` | Testes unitários (xUnit) multiplataforma. |
| `tests/SwiftMail.Tests.Integration` | Testes contra Dovecot/Postfix reais e testes de TLS. |
| `tests/SwiftMail.Tests.App` | Testes WPF (somente Windows). |

## Compilar e executar

Requer o SDK do .NET 10.

```bash
dotnet build SwiftMail.slnx
```

```bash
dotnet run --project src/SwiftMail.App
```

Testes:

```bash
dotnet test tests/SwiftMail.Tests.Unit
```

```bash
sudo bash tests/integration/setup-mail-servers.sh && dotnet test tests/SwiftMail.Tests.Integration
```

(O script cria servidores locais descartáveis com usuários fictícios — somente Linux/Ubuntu.)

## Executável único para Windows

```bash
dotnet publish src/SwiftMail.App -c Release -r win-x64 -o dist
```

Gera `dist/SwiftMail.exe`. Veja [docs/PUBLICACAO.md](docs/PUBLICACAO.md) para releases automáticas e atualização.

## Documentação

- [OAuth com Gmail](docs/OAUTH_GMAIL.md)
- [OAuth com Microsoft, Yahoo e outros](docs/OAUTH_OUTROS.md)
- [Publicação e atualização automática](docs/PUBLICACAO.md)
- [Acessibilidade e atalhos](docs/ACESSIBILIDADE.md)

## Dados

Banco, logs, cache de anexos e backups ficam em `%LOCALAPPDATA%\SwiftMail`
(ou na pasta indicada por `SWIFTMAIL_DATA_DIR`). Instalação por usuário em `%LOCALAPPDATA%\Programs\SwiftMail`.

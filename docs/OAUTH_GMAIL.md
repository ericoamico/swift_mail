# Configurar OAuth para Gmail

Formas de entrar no Gmail pelo SwiftMail:

1. **Senha de app (recomendado hoje)**: o assistente de conta tem um botão que abre
   <https://myaccount.google.com/apppasswords>; crie a senha (exige verificação em duas etapas) e cole no campo Senha.
2. **Cliente incluído na release**: se o mantenedor cadastrou `SWIFTMAIL_GOOGLE_CLIENT_ID` e
   `SWIFTMAIL_GOOGLE_CLIENT_SECRET` como secrets do repositório (veja `PUBLICACAO.md`), o botão
   "Entrar com o Google" funciona sem configuração. Atenção às restrições do Google abaixo.
3. **Cliente próprio do usuário**: os passos a seguir.

### Restrições do Google para o escopo de e-mail

O escopo `https://mail.google.com/` é **restrito**:
- App em modo *Teste*: só contas cadastradas em "Usuários de teste" e o login expira a cada 7 dias.
- App publicado sem verificação: até 100 usuários no total, com tela de aviso "app não verificado".
- Uso sem limites: exige verificação do Google e avaliação de segurança anual (CASA) paga.

## 1. Criar o cliente no Google Cloud Console

1. Acesse <https://console.cloud.google.com/> e crie (ou escolha) um projeto.
2. **APIs e serviços → Biblioteca**: ative a **Gmail API** (necessária para o escopo de e-mail ser oferecido).
3. **APIs e serviços → Tela de consentimento OAuth** (Google Auth Platform):
   - Tipo de usuário: *Externo* (ou *Interno* em Google Workspace).
   - Adicione o escopo `https://mail.google.com/` (escopo restrito — exigido pelo Google para IMAP/SMTP).
   - Enquanto o app estiver em *Teste*, adicione as contas que vão usá-lo em **Usuários de teste**.
     Em modo teste os tokens de atualização expiram após 7 dias. Para uso amplo é preciso publicar o app,
     e escopos restritos exigem a verificação do Google.
4. **Credenciais → Criar credenciais → ID do cliente OAuth**, tipo **App para computador** (*Desktop app*).
5. Anote o **Client ID** e o **Client Secret**. Em apps de desktop o "secret" não é confidencial
   segundo o Google, mas o SwiftMail o guarda cifrado (DPAPI) mesmo assim.

Não é necessário cadastrar URI de redirecionamento: clientes de desktop aceitam `http://127.0.0.1:<porta>`,
que o SwiftMail abre em uma porta aleatória somente durante o login (PKCE S256 + verificação de `state`).

## 2. Informar o cliente ao SwiftMail (qualquer uma das opções)

- **No aplicativo**: Configurações → aba *OAuth* → Google: cole Client ID e Client Secret → Salvar.
- **Variáveis de ambiente**: `SWIFTMAIL_GOOGLE_CLIENT_ID` e `SWIFTMAIL_GOOGLE_CLIENT_SECRET`.
- **Arquivo** `%LOCALAPPDATA%\SwiftMail\oauth-clients.json` (modelo em `oauth-clients.example.json`).

Ordem de prioridade: variáveis de ambiente → valores salvos no app → arquivo.

## 3. Adicionar a conta

Contas → Adicionar → informe o endereço `@gmail.com` (ou domínio Workspace hospedado no Google).
O assistente detecta o Google e oferece **Entrar com o Google**; o navegador padrão abre, você autoriza
e volta ao SwiftMail. IMAP `imap.gmail.com:993` e SMTP `smtp.gmail.com:465`/`587` usam XOAUTH2.

## Problemas comuns

- `access_denied` / app bloqueado: a conta não está em *Usuários de teste* ou o app não foi verificado.
- Token expira a cada 7 dias: app em modo *Teste*. Publique-o.
- "IMAP desativado": em contas Workspace o administrador pode ter desativado IMAP.

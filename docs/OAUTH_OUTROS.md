# OAuth com Microsoft, Yahoo e provedores personalizados

Nenhuma credencial OAuth acompanha o SwiftMail. Configure o seu próprio cliente.

## Microsoft (Outlook.com, Hotmail, Microsoft 365)

1. <https://entra.microsoft.com/> → **Aplicativos → Registros de aplicativo → Novo registro**.
2. Tipos de conta: *Contas em qualquer diretório organizacional e contas Microsoft pessoais*
   (ou apenas a sua organização; nesse caso informe o *tenant*).
3. **Autenticação → Adicionar plataforma → Aplicativos móveis e da área de trabalho**, URI de redirecionamento
   `http://localhost`. Ative *Permitir fluxos de clientes públicos*. Não crie segredo (cliente público + PKCE).
4. **Permissões de API → Adicionar → APIs que minha organização usa → Office 365 Exchange Online**
   (ou Microsoft Graph → permissões delegadas): `IMAP.AccessAsUser.All`, `SMTP.Send`, e `offline_access`.
5. Em Microsoft 365 o administrador pode precisar conceder consentimento e habilitar
   *SMTP autenticado* para a caixa de correio.
6. No SwiftMail: Configurações → OAuth → Microsoft (Client ID e, opcionalmente, tenant),
   ou `SWIFTMAIL_MICROSOFT_CLIENT_ID` / `SWIFTMAIL_MICROSOFT_TENANT`.

Servidores: `outlook.office365.com:993` (IMAP) e `smtp.office365.com:587` (STARTTLS obrigatório).

## Yahoo Mail

O Yahoo só libera OAuth para IMAP/SMTP a aplicativos aprovados por eles (formulário de acesso à Mail API).
Sem essa aprovação, use **senha de app** (Segurança da conta → Gerar senha de app). Com aprovação:
registre o app em <https://developer.yahoo.com/apps/>, redirecionamento `http://localhost`, permissão
*Mail – Read/Write*, e informe Client ID/Secret em Configurações → OAuth → Yahoo.

## Provedor personalizado

Inclua em `%LOCALAPPDATA%\SwiftMail\oauth-clients.json` (veja `oauth-clients.example.json`):

- `customProviders[]`: `id`, `displayName`, `authorizationEndpoint`, `tokenEndpoint` (**somente HTTPS**;
  entradas HTTP são ignoradas), `scopes`, `redirectHost` (`127.0.0.1` ou `localhost`), `mailHosts`
  (servidores IMAP/SMTP que devem sugerir este provedor) e, opcionalmente, `revocationEndpoint` e
  `extraAuthorizationParameters`.
- `clients.<id>`: `clientId` e, se o provedor exigir, `clientSecret`.

O servidor IMAP/SMTP precisa aceitar SASL XOAUTH2 ou OAUTHBEARER. Reinicie o SwiftMail após editar o arquivo.

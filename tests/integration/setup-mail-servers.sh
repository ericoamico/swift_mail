#!/usr/bin/env bash
# Sets up local, throw-away IMAP (Dovecot) and SMTP (Postfix) servers for SwiftMail integration tests on Ubuntu.
#  * TLS everywhere with a locally generated test CA that is added to the system trust store, so the client keeps
#    full certificate validation (no "accept any certificate" shortcuts).
#  * Two fictitious users on the domain swiftmail.test with random passwords generated at run time.
#  * Postfix delivers to Dovecot over LMTP, so a message sent over SMTP can be read back over IMAP.
# Requires root. Writes the connection settings to $SWIFTMAIL_IT_ENV (default: /tmp/swiftmail-it/it.env).
set -euo pipefail

ROOT=/tmp/swiftmail-it
ENV_FILE=${SWIFTMAIL_IT_ENV:-$ROOT/it.env}
DOMAIN=swiftmail.test
HOST=mail.swiftmail.test

export DEBIAN_FRONTEND=noninteractive
if ! command -v dovecot >/dev/null || ! command -v postfix >/dev/null || [ ! -e /usr/lib/dovecot/lmtp ]; then
  apt-get update -qq
  apt-get install -y -qq dovecot-imapd dovecot-lmtpd postfix openssl >/dev/null
fi

# The Dovecot configuration below uses the 2.3 syntax (Ubuntu 24.04). Dovecot 2.4 changed the format.
case "$(dovecot --version)" in
  2.3.*) ;;
  *) echo "Dovecot $(dovecot --version) não suportado por este script (requer 2.3.x, ex.: Ubuntu 24.04)." >&2; exit 2 ;;
esac

mkdir -p "$ROOT"/{tls,mail}
grep -q " $HOST" /etc/hosts || echo "127.0.0.1 $HOST" >> /etc/hosts

# ---- test CA, CRL and server certificate ----
# The client checks certificate revocation, so the test CA publishes a real CRL over HTTP on the loopback
# interface (like a production CA does) instead of the client relaxing its validation.
CRL_PORT=18080
cd "$ROOT/tls"
if [ ! -f crl/ca.crl ]; then
  rm -f ./*.crt ./*.key ./*.csr ./*.srl index.txt* crlnumber*
  mkdir -p crl
  openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj "/CN=SwiftMail Integration Test CA" \
    -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,keyCertSign,cRLSign" -keyout ca.key -out ca.crt >/dev/null 2>&1
  openssl req -newkey rsa:2048 -nodes -subj "/CN=$HOST" -keyout server.key -out server.csr >/dev/null 2>&1
  printf "subjectAltName=DNS:%s,DNS:localhost,IP:127.0.0.1\nextendedKeyUsage=serverAuth\ncrlDistributionPoints=URI:http://127.0.0.1:%s/ca.crl\n" "$HOST" "$CRL_PORT" > ext.cnf
  openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 30 -extfile ext.cnf -out server.crt >/dev/null 2>&1
  touch index.txt; echo 1000 > crlnumber
  cat > ca.cnf <<CNF
[ ca ]
default_ca = test_ca
[ test_ca ]
database = $ROOT/tls/index.txt
crlnumber = $ROOT/tls/crlnumber
certificate = $ROOT/tls/ca.crt
private_key = $ROOT/tls/ca.key
default_md = sha256
default_crl_days = 30
CNF
  openssl ca -config ca.cnf -gencrl -out crl/ca.pem.crl >/dev/null 2>&1
  openssl crl -in crl/ca.pem.crl -outform DER -out crl/ca.crl
fi
cp ca.crt /usr/local/share/ca-certificates/swiftmail-integration-test-ca.crt
update-ca-certificates >/dev/null 2>&1
chmod 644 server.crt; chmod 640 server.key; chgrp dovecot server.key 2>/dev/null || true
pkill -f "http.server $CRL_PORT" 2>/dev/null || true
setsid python3 -m http.server "$CRL_PORT" --bind 127.0.0.1 --directory "$ROOT/tls/crl" </dev/null >/dev/null 2>&1 &

# ---- users (random test-only passwords) ----
id vmail >/dev/null 2>&1 || useradd -r -U -d "$ROOT/mail" -s /usr/sbin/nologin vmail
chown -R vmail:vmail "$ROOT/mail"
ALICE_PW=$(openssl rand -hex 16)
BOB_PW=$(openssl rand -hex 16)
VUID=$(id -u vmail); VGID=$(id -g vmail)
{
  echo "alice@$DOMAIN:$(doveadm pw -s SHA512-CRYPT -p "$ALICE_PW"):$VUID:$VGID::$ROOT/mail/alice"
  echo "bob@$DOMAIN:$(doveadm pw -s SHA512-CRYPT -p "$BOB_PW"):$VUID:$VGID::$ROOT/mail/bob"
} > "$ROOT/users.passwd"
chown root:dovecot "$ROOT/users.passwd"; chmod 640 "$ROOT/users.passwd"

# ---- Dovecot ----
cat > /etc/dovecot/local.conf <<CONF
protocols = imap lmtp
listen = 127.0.0.1
ssl = required
ssl_cert = <$ROOT/tls/server.crt
ssl_key = <$ROOT/tls/server.key
ssl_min_protocol = TLSv1.2
disable_plaintext_auth = yes
auth_mechanisms = plain login
mail_location = maildir:~/Maildir
mail_plugins = \$mail_plugins
first_valid_uid = 100
passdb {
  driver = passwd-file
  args = scheme=SHA512-CRYPT $ROOT/users.passwd
}
userdb {
  driver = passwd-file
  args = $ROOT/users.passwd
}
namespace inbox {
  inbox = yes
  separator = /
  mailbox Drafts {
    special_use = \Drafts
    auto = subscribe
  }
  mailbox Sent {
    special_use = \Sent
    auto = subscribe
  }
  mailbox Trash {
    special_use = \Trash
    auto = subscribe
  }
  mailbox Archive {
    special_use = \Archive
    auto = subscribe
  }
  mailbox Junk {
    special_use = \Junk
    auto = subscribe
  }
}
service imap-login {
  inet_listener imap {
    port = 10143
  }
  inet_listener imaps {
    port = 10993
    ssl = yes
  }
}
service lmtp {
  unix_listener /var/spool/postfix/private/dovecot-lmtp {
    mode = 0600
    user = postfix
    group = postfix
  }
}
service auth {
  unix_listener /var/spool/postfix/private/auth {
    mode = 0660
    user = postfix
    group = postfix
  }
}
protocol imap {
  mail_max_userip_connections = 50
}
CONF
# Keep only our configuration active for the SSL settings of the distribution defaults.
sed -i 's/^\(ssl_cert\|ssl_key\|ssl =\)/#\1/' /etc/dovecot/conf.d/10-ssl.conf 2>/dev/null || true

# ---- Postfix ----
postconf -e "myhostname = $HOST" \
  "mydestination = localhost" \
  "inet_interfaces = loopback-only" \
  "inet_protocols = ipv4" \
  "virtual_mailbox_domains = $DOMAIN" \
  "virtual_transport = lmtp:unix:private/dovecot-lmtp" \
  "smtpd_tls_cert_file = $ROOT/tls/server.crt" \
  "smtpd_tls_key_file = $ROOT/tls/server.key" \
  "smtpd_tls_security_level = may" \
  "smtpd_sasl_type = dovecot" \
  "smtpd_sasl_path = private/auth" \
  "smtpd_sasl_auth_enable = no" \
  "smtpd_relay_restrictions = permit_sasl_authenticated, reject_unauth_destination" \
  "maillog_file_prefixes = /var, /dev/stdout, /tmp" \
  "maillog_file = $ROOT/postfix.log" \
  "compatibility_level = 3.6"
# Submission (STARTTLS required) on 10587 and SMTPS (implicit TLS) on 10465; both require authentication.
sed -i '/^10587 \|^10465 \|^  -o smtpd_tls_security_level=encrypt\|^  -o smtpd_tls_wrappermode=yes\|^  -o smtpd_sasl_auth_enable=yes\|^  -o smtpd_client_restrictions=permit_sasl_authenticated,reject/d' /etc/postfix/master.cf
cat >> /etc/postfix/master.cf <<CONF
10587 inet n - y - - smtpd
  -o smtpd_tls_security_level=encrypt
  -o smtpd_sasl_auth_enable=yes
  -o smtpd_client_restrictions=permit_sasl_authenticated,reject
10465 inet n - y - - smtpd
  -o smtpd_tls_wrappermode=yes
  -o smtpd_sasl_auth_enable=yes
  -o smtpd_client_restrictions=permit_sasl_authenticated,reject
CONF

# ---- (re)start ----
doveadm stop >/dev/null 2>&1 || true
postfix stop >/dev/null 2>&1 || true
for i in $(seq 1 40); do
  pgrep -x dovecot >/dev/null || pgrep -f "postfix/master" >/dev/null || break
  sleep 0.25
done
dovecot </dev/null >/dev/null 2>&1
(postfix start || postfix reload) </dev/null >/dev/null 2>&1
for i in $(seq 1 30); do
  (exec 3<>/dev/tcp/127.0.0.1/10993) 2>/dev/null && (exec 3<>/dev/tcp/127.0.0.1/10587) 2>/dev/null && break
  sleep 0.5
done

cat > "$ENV_FILE" <<ENVF
SWIFTMAIL_IT_HOST=$HOST
SWIFTMAIL_IT_IMAPS_PORT=10993
SWIFTMAIL_IT_IMAP_STARTTLS_PORT=10143
SWIFTMAIL_IT_SMTPS_PORT=10465
SWIFTMAIL_IT_SUBMISSION_PORT=10587
SWIFTMAIL_IT_USER1=alice@$DOMAIN
SWIFTMAIL_IT_PASS1=$ALICE_PW
SWIFTMAIL_IT_USER2=bob@$DOMAIN
SWIFTMAIL_IT_PASS2=$BOB_PW
ENVF
chmod 600 "$ENV_FILE"
echo "Servidores de teste prontos. Variáveis em $ENV_FILE"

# Androids sob demanda para ativar números de WhatsApp (SDD §38)

Um Android (Redroid em Docker) por número, na VPS Oracle ARM. Só fica ligado enquanto você ativa ou reconecta o número.

## 1. Instalar na VPS (uma vez)

```bash
sudo install -m 755 deploy/android/bim-android /usr/local/bin/bim-android
sudo bim-android preparar
sudo docker pull redroid/redroid:12.0.0_64only-latest
```

`preparar` recusa kernel com páginas de 64 KB. No kernel Oracle atual (7.0.0-oracle) o binder já vem embutido e usa binderfs, então não aparece `/dev/binder*` e não precisa de pacote extra. Só se `preparar` disser que o módulo não existe, instale `linux-modules-extra-$(uname -r)`. Se acontecer, instale o kernel `linux-oracle` comum (sem `-64k`) e reinicie.

## 2. No seu PC Windows (uma vez)

Baixe o scrcpy em https://github.com/Genymobile/scrcpy/releases (zip `win64`, já traz o `adb`) e extraia em `C:\scrcpy`.

## 3. Ativar um número

Na VPS (os nomes são só para você identificar):

```bash
sudo bim-android criar numero1
sudo bim-android ligar numero1
ANDROID_SSH=ubuntu@147.15.15.173 bim-android acesso numero1
```

O último comando mostra o túnel SSH e o `scrcpy` para rodar no PC; a tela do Android abre numa janela.

Instale o WhatsApp (APK oficial de https://www.whatsapp.com/android, ou o WhatsApp Business):

```bash
sudo bim-android instalar-apk numero1 WhatsApp.apk
```

Abra o WhatsApp na janela, digite o número e cole o código do SMS que aparece no site onde você comprou o número.

## 4. Conectar na Evolution API (sem QR code)

O Android não tem câmera, então use o **código de pareamento**:

1. Na Evolution API, peça o código para a instância com o número: `GET /instance/connect/<instancia>?number=55DDDNUMERO` (header `apikey`). A resposta traz `pairingCode` (8 letras/números).
2. No WhatsApp do Android: **Configurações > Aparelhos conectados > Conectar aparelho > Conectar com número de telefone**, e digite o código.

Plano B, se o pareamento por código falhar: abrir o QR numa câmera virtual. Não está montado aqui.

## 5. Desligar

```bash
sudo bim-android desligar numero1
```

A conta fica guardada em `/opt/bim-android/numero1/data`. Para reconectar depois, é só `ligar` de novo.

**Importante:** o WhatsApp desconecta os aparelhos conectados (a Evolution API) quando o celular principal fica uns 14 dias sem abrir. Ligue cada Android pelo menos uma vez por semana por alguns minutos, com o WhatsApp aberto, e desligue de novo.

## Cuidados

- A VPS tem 2 vCPUs: o ideal é ligar um por vez. No máximo 3 ligados ao mesmo tempo (`ANDROID_MAX`), 3 GB cada (`ANDROID_MEM`).
- O ADB nunca fica aberto na internet: só em `127.0.0.1`, acessado pelo túnel SSH.
- Números ativados em IP de datacenter têm mais risco de bloqueio. Ative um por vez, use o SMS real e não use o Android para conversar: depois de conectado na Evolution API, desligue.

## Painel web (ligar, desligar, criar e ver a tela pelo navegador)

Endereços: https://android.bonomisistemas.com.br (lista e botões) e https://android-tela.bonomisistemas.com.br (tela, via ws-scrcpy). Os dois pedem usuário e senha.

Instalação na VPS (uma vez):

```bash
sudo useradd --system --create-home --shell /usr/sbin/nologin bim-android
sudo install -m 440 deploy/android/painel/sudoers-bim-android /etc/sudoers.d/bim-android
sudo install -D -m 644 deploy/android/painel/bim_android_web.py /opt/bim-android-painel/bim_android_web.py
sudo apt install -y adb nodejs npm apache2-utils
sudo git clone https://github.com/NetrisTV/ws-scrcpy /opt/ws-scrcpy && cd /opt/ws-scrcpy && sudo npm install && sudo npm run dist
sudo install -m 644 deploy/android/painel/ws-scrcpy-config.yaml /opt/ws-scrcpy/config.yaml
sudo chown -R bim-android /opt/ws-scrcpy
sudo install -m 644 deploy/android/painel/*.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now bim-android-painel ws-scrcpy
sudo install -m 644 deploy/android/painel/nginx-android.conf /etc/nginx/sites-enabled/android.conf
sudo htpasswd -c /etc/nginx/android.htpasswd alcimar && sudo nginx -t && sudo systemctl reload nginx
```

Na Cloudflare: registros A `android` e `android-tela` para 147.15.15.173, com proxy (nuvem laranja).

O painel roda como o usuário `bim-android`, que só pode executar o `bim-android` com sudo. Ao ligar, o painel conecta o adb local ao Android, e o ws-scrcpy mostra esse Android na lista dele.

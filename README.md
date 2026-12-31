# Vigia Local

Monitoramento de entrada para lojas, separado do Artho AI. O computador Windows recebe vídeo RTSP de um gravador na mesma rede, acompanha pessoas com identificadores temporários e conta o cruzamento de uma linha no sentido de entrada, sem reconhecimento facial. O [site e app instalável](https://vigia-local.pages.dev/) recebem eventos. Em **Equipe e avisos**, é possível optar por anexar uma miniatura JPEG de até 24 KB. O link da imagem expira em 10 minutos. A senha da câmera fica no PC. O vídeo também, a menos que você libere a **Câmera ao vivo no celular**.

## Como usar

1. Instale o [Vigia Local para Windows](https://github.com/BlackGen3ral/vigia-local/releases/latest).
2. Informe IP local, porta, canal e credenciais do gravador. Ao conectar, mantenha a entrada vazia até a calibração terminar. Clique em **Marcar porta** (ou **Ajustar linha da porta**) e arraste uma linha sobre o piso da porta; depois, **Concluir**. A seta indica a entrada: use **Inverter direção** para apontá-la para dentro da loja. A área antiga é preservada, mas é preciso desenhar a linha para ativar a nova contagem.
3. Vincule a loja com a chave de instalação entregue pelo administrador do serviço. Em **Equipe e avisos**, crie a **Senha da loja**. Quem tem a senha entra pelo celular; compartilhe apenas com a equipe. Trocar a senha impede novas entradas com a antiga, mas não desconecta os celulares que já entraram. O serviço guarda só um código derivado da senha e bloqueia temporariamente depois de várias tentativas erradas.
4. Abra o painel em vigia-local.pages.dev e informe a senha da loja. No Android, [baixe o APK assinado](https://vigia-local.pages.dev/api/android/apk/latest), abra o Vigia Local e digite a senha. No iPhone, use **Adicionar à Tela de Início** no Safari. Ative os avisos e use **Enviar aviso de teste** no Windows.
5. Fechar a janela deixa o Vigia na bandeja. O PC e o gravador precisam ficar ligados. Você pode habilitar a inicialização com o Windows.

A linha, a área anterior e as credenciais são protegidas pela conta do Windows neste PC. O painel remoto exibe os eventos recentes. Cada pessoa acompanhada que cruza a linha de fora para dentro gera um registro, inclusive em grupos e em intervalos menores que 20 segundos. O intervalo de 20 segundos controla apenas os avisos sonoros e remotos; o histórico e o total continuam contando. O Android e o painel mostram também entradas sem novo aviso. O total começa com a migração 005, sem reconstruir eventos antigos descartados; os registros anteriores permanecem disponíveis. O acompanhamento é geométrico, tolera breves falhas e não usa reconhecimento facial. Oclusões, cruzamentos entre pessoas e reconexões podem afetar a precisão; pessoas já dentro da loja ao iniciar não geram entrada. Quem é visto primeiro dentro da loja não conta como chegada, e quem sai por alguns segundos e volta, ainda acompanhado pela câmera, não conta de novo. A precisão depende da posição da câmera, do tamanho das pessoas e da iluminação.

## Android nativo

O aplicativo é instalado por APK no Android 8 ou mais recente. Ative os avisos no app e permita as notificações. Um serviço visível na barra de notificações mantém uma conexão em espera e busca o aviso assim que o serviço o anuncia. Sem essa conexão, consulta a cada 25 segundos quando o Android permite acesso à rede. Após reiniciar o celular ou atualizar o aplicativo, o Vigia tenta retomar os avisos se estiverem ativados e autorizados. Se o Android restringir a inicialização em segundo plano, reabra o aplicativo. O som segue os canais do Android: Chegadas e testes, Perigo (portão e área externa) e Vigia ou câmera parou.

## Câmera ao vivo no celular

Vem desligada. No Windows, abra **Equipe e avisos**, ligue **Permitir ver a câmera no celular** e escolha as câmeras. Todo celular vinculado à loja pelo app Android passa a poder assistir a elas, inclusive os vinculados antes. O app começa sozinho no Wi-Fi e pede um toque nos dados móveis (cerca de 12 MB por minuto).

O PC abre uma conexão de saída para o serviço (`/api/live/host`) e o app se conecta em `/api/live/watch`; não é preciso abrir portas no roteador. As imagens JPEG, de até 640 pixels de largura, passam pela memória de um Durable Object (`live.js`) por TLS, sem gravação, e só são enviadas enquanto alguém assiste. Não há criptografia de ponta a ponta. O limite é de 6 celulares ao mesmo tempo. O PC mostra quantos estão assistindo.

`node --test tests/live.test.js` executa o serviço localmente. `tests/Live` envia uma gravação a esse serviço e `tests/android/LiveSocketTest.java` a recebe com o código do app. `scripts/check-android.sh` compila o app sem Gradle e gera um APK de teste, instalado ao lado do oficial.

## Quando o Vigia para

O serviço confere a cada minuto se o computador continua enviando sinal. Depois de 3 minutos de silêncio, avisa os celulares uma vez, e avisa de novo quando ele volta. Se só a câmera da entrada parar por cerca de um minuto e meio, ou uma câmera da garagem ou da área externa por 3 minutos, o próprio computador avisa qual foi. Esses avisos não contam como chegadas.

## Garagem e área externa

Vem desligado. Em **Equipe e avisos**, o Vigia pode avisar quando o portão da garagem fica aberto e quando há uma pessoa na área externa. A piscina só é vigiada se você marcar a opção. O portão é aprendido fechado: marque a área dele na imagem e confirme. O app compara a textura dessa área com a referência; algo parado na frente do portão pode ser confundido com portão aberto. A referência da visão noturna é aprendida sozinha se o portão estiver fechado e visível quando a câmera mudar de modo com o app aberto. Se estiver escuro demais para ver o portão, o Vigia não avisa: para vigiar à noite, ilumine o portão. Esses avisos não entram na contagem de chegadas.

`tests/Watch` simula essas situações com imagens que ficam fora do repositório.

## Publicação

Uma tag estável no formato `v1.2.3` cria um instalador Windows, um APK Android assinado e seus manifestos SHA-256 no GitHub. O Android verifica e baixa atualizações dentro do próprio app ao abrir, sem abrir navegador ou GitHub. Verifica tamanho, SHA-256, identidade, versão e assinatura do APK antes de abrir o instalador do Android. Na primeira vez, autorize o Vigia a instalar atualizações. A confirmação da instalação continua sendo exigida pelo Android. Se houver erro ou cancelamento, use o botão de atualização para tentar novamente. O Windows procura novas versões ao abrir e a cada 30 minutos, baixa o instalador verificado e aplica quando a câmera está desconectada. Se ela estiver conectada, escolha **Instalar atualização** em Configurações para pausar o monitoramento e atualizar. A publicação usa `CLOUDFLARE_API_TOKEN` para o Worker e `CLOUDFLARE_PAGES_API_TOKEN` para o site no Pages. O painel antigo permanece acessível para os aparelhos já vinculados.

Para compilar localmente, use `./scripts/build-windows.ps1` com .NET 10 e Inno Setup. O site usa `npm ci` e `npm run deploy`. O Worker usa D1 com o esquema em `schema.sql` e as migrações em `migrations/` e os segredos `ENROLL_KEY`, `VAPID_PUBLIC` e `VAPID_PRIVATE`.

O modelo YOLOX-S vem do [OpenCV Zoo](https://github.com/opencv/opencv_zoo/tree/main/models/object_detection_yolox) e sua licença acompanha o app. Ele roda pelo ONNX Runtime na placa de vídeo (DirectML) e, quando não há uma compatível, no processador. A análise amplia a região da porta na resolução original da câmera.

O painel **Chegadas hoje** guarda horários e quantidades do dia em `chegadas-hoje.json`, na pasta de dados do app. As fotos dessa lista ficam só na memória e somem ao encerrar. A tela **Movimento** soma pessoas por dia e por hora nos últimos 7 ou 30 dias, a partir de `movimento.json`, que fica só neste PC e guarda até 400 dias, sem fotos.

## Migração da contagem 1.3.0

Antes de publicar o Worker 1.3.0, aplique apenas migrations/005-directional-counting.sql no banco existente pela conexão administrativa Cloudflare. A mudança adiciona campos e um gatilho, preservando eventos e vínculos. O token de publicação do GitHub continua limitado ao serviço e ao site. Opcionalmente, scripts/migrate-counting.mjs verifica e aplica essa migração com uma credencial D1 autorizada. Use a opção deploy_only do workflow para publicar o serviço e o site sem recompilar aplicativos. A migração 005 foi aplicada em produção em 09/11/2026; 36 eventos e o vínculo existente foram preservados na verificação.

## Distribuição Android 1.3.1

O workflow prepara o APK assinado e um manifesto SHA-256 com scripts/prepare-android-update.mjs antes de publicar o serviço e o site. Os arquivos gerados ficam ignorados pelo Git em site/android-update.json e site/android-update/. O app consulta /api/android/update e baixa /api/android/apk/vVERSAO pelo próprio endereço do Vigia. Não há requisição ao GitHub no celular ou no atendimento desses endpoints. Para publicação local, execute a preparação antes do deploy. Na primeira instalação da 1.3.1, use o APK direto do site; as próximas versões são baixadas pelo app, com confirmação do instalador Android.

## Reconexão no Windows 1.4.14

Depois de receber vídeo, o Vigia guarda nas configurações protegidas um resumo SHA-256 do identificador anunciado pelo gravador Intelbras no desafio RTSP compatível. Se o endereço deixar de responder ou apresentar outro identificador, o app verifica até oito endereços antes e oito depois na mesma faixa /24, na porta configurada, sem enviar credenciais nessa busca. O identificador ajuda a encontrar o equipamento e pode ser imitado. Use uma rede de confiança.

O IP novo é salvo depois do primeiro quadro. A linha de entrada é mantida e as prévias seguem a nova conexão. As tentativas de vídeo chegam a intervalos de 30 segundos e a busca de endereços se repete após pelo menos um minuto enquanto o gravador estiver ausente. Gravadores sem identificador compatível usam o IP configurado. Para mudanças fora da faixa, atualize o IP manualmente ou reserve o endereço do gravador no DHCP.

Execute os testes com dotnet run --project tests/Recovery e dotnet run --project tests/Tracking. Com uma gravação da entrada, `tests/Replay <vídeo>` mede a contagem em condições difíceis (use `--cpu` para testar sem placa de vídeo) e `tests/Screens <vídeo> <pasta>` gera imagens das telas sem usar as configurações da loja.

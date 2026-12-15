# Câmera e microfone

Escopo: codex-cam2.md, falhas 1–12 e melhorias 1–13. Sem WebRTC, dependências, commit ou push.

- Corrigir JPEG, descarte, cancelamento, concorrência, amostragem e qualidade em Camera/CameraPreset; verificar lógica pura no harness.
- Vincular foto e aberturas às sessões por aparelho. Identificar abertura no fechamento, renovar lease e permitir reconexão somente enquanto o servidor autorizar.
- Completar captura de microfone em erro, converter formato validado com reamostragem NAudio e limitar fila por duração; testar buffers, conversão e término.
- Integrar estados, preferências, prévia de foto, retomada de áudio, indicador global, tela cheia, zoom e wake lock no PWA. Preservar gestos da imagem contra o voltar pela borda.
- Executar dotnet run --project Orbit.Tests, node --check nos dois scripts; revisar diff com agente independente só leitura, corrigir achados reais e repetir verificações.

Foco da revisão: parada durante inicialização/foto; fechamento antigo após reabertura; reconexão após Encerrar; recursos de áudio já agendados; Safari/PWA em segundo plano e mudanças de orientação.

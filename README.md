# Mestre Download Manager (MDM)

[English](README.en.md)

Gerenciador de downloads para Windows 10 e 11, no estilo dos clássicos: divide o arquivo em várias conexões, pausa e continua, e pega os downloads e vídeos direto do navegador. Feito em C# (.NET 10, WPF), com extensão para Edge, Chrome, Brave, Opera e Vivaldi.

**[Baixar a versão mais recente](https://github.com/MestreTM/downloadmanager-mtm/releases/latest)**

![Janela principal](docs/principal.png)

## Instalar

1. Baixe o `MDM-Setup-x.y.z.exe` na página acima e execute. Não precisa de administrador nem do .NET instalado.
2. No programa, clique em **Navegador** e siga os quatro passos para ligar a extensão.

O instalador não tem assinatura digital paga, então o Windows pode mostrar "O Windows protegeu o computador". Nesse caso, clique em **Mais informações** e em **Executar assim mesmo**. O código SHA-256 de cada arquivo aparece na página da versão.

## O que faz

- Até 32 conexões por arquivo, com divisão dinâmica; pausa e retoma mesmo depois de fechar o programa ou de uma queda.
- Pega downloads do navegador com a sua sessão (cookies), botão sobre vídeos com as qualidades de cada um, "baixar todos os links".
- HTTP, HTTPS, FTP/FTPS e vídeo HLS (`.m3u8`), com escolha de qualidade.
- Arraste os downloads concluídos para uma pasta ou um programa.
- Contas: usuário e senha (HTTP/FTP) ou login na própria página do site.
- Temas (claro, escuro, automático e outros cinco) com cor de destaque à escolha.
- Pasta temporária opcional para os downloads incompletos, que pode ficar em outro disco.
- Filas, agendador, limite de velocidade, categorias, proxy, vários links, sequência numerada, monitor de links copiados.
- Atualização automática.
- Em português, inglês, espanhol, francês, alemão, italiano, russo, chinês simplificado, japonês e coreano, conforme o idioma do Windows.

## Atualizações

O MDM consulta as [Releases](https://github.com/MestreTM/downloadmanager-mtm/releases) deste repositório ao abrir e a cada 12 horas. Nenhum outro servidor participa. Ele baixa o instalador, confere o tamanho e o SHA-256 publicados pelo GitHub e instala quando nada está baixando e a janela está fechada. Com a janela aberta, aparece o botão **Atualizar para x.y.z** embaixo.

Em **Opções > Geral** dá para só receber o aviso ou desligar. **Ajuda > Procurar atualizações** consulta na hora.

## Limites conhecidos

- Não baixa vídeo com DRM, transmissão ao vivo, nem YouTube.
- Quando o site entrega áudio e imagem separados, o MDM junta os dois em um MP4 sem recodificar. Em trechos MPEG-TS, isso vale para H.264 com AAC.
- Downloads gerados por formulário (POST) e janelas anônimas ficam no navegador.
- Firefox não é compatível.

Baixe apenas conteúdo que você tem direito de usar.

## Privacidade

O programa não coleta nem envia dados de uso. Fora os downloads que você pede e os sites em que você entra, ele só fala com o GitHub, para as atualizações. Os dados ficam em `%LOCALAPPDATA%\MestreDownloadManager`, com senhas e cookies criptografados pelo Windows (DPAPI). O registro de erros é o `mdm.log`, na mesma pasta.

## Para desenvolver

| Pasta | Conteúdo |
| --- | --- |
| `src/MDM.Core` | Motor de download, filas, contas, atualizador, canal local |
| `src/MDM.App` | Interface WPF |
| `src/MDM.Host` | Ponte com o navegador (Native Messaging) |
| `extension` | Extensão Manifest V3 |
| `tests/MDM.Tests` | Testes contra um servidor local |
| `installer`, `build.ps1` | Geração do instalador |

Precisa do SDK do .NET 10 e do PowerShell 7. Compilar: `pwsh build.ps1`. Testar: `dotnet run --project tests/MDM.Tests`.

### Textos e idiomas

O texto em português no código é a própria chave: `T("Baixar")`, `F("Restam {0}", n)` ou, no XAML, `{l:T 'Baixar'}`. As traduções ficam em `src/MDM.Core/Idiomas`, as da extensão em `extension/_locales` e as do instalador em `installer/mdm.iss`. Os testes acusam texto sem tradução. Um idioma novo precisa do arquivo e de uma linha em `Lang.All`.

### Publicar uma versão

1. Mude `<Version>` em `Directory.Build.props` e escreva as novidades em `docs/novidades.md`, em português e em inglês (a partir de `## What's new`).
2. Envie com uma tag igual à versão: `git tag v1.3.1 && git push origin main v1.3.1`.

O GitHub Actions testa, gera o instalador e publica a Release. Os programas instalados a encontram sozinhos.

## Licença

[GNU GPL v3](LICENSE). Você pode usar, estudar, modificar e distribuir. Quem distribuir uma versão modificada precisa publicar o código dela sob a mesma licença.

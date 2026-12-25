# Heroes Reforged

Mod **Heroes Reforged** para **JondoEmu / Dofus Unity 3.8.2.5**. Permite conectar múltiplos personagens da mesma conta simultaneamente e alternar entre eles com `Ctrl+Tab`.

## Destaques da v1.0.0

- **Grade de Heróis com rolagem vertical** (`ScrollView`, 4 colunas) sem limite fixo de 8 slots visíveis.
- **Correção da visibilidade de estados/buffs e medalhão** para Heróis.
- **Suporte completo** a servidor (`net10.0`, Server API v2) e cliente (`net6.0`, MelonLoader).

## Requisitos

- **JondoEmu** com servidor `Experimental 3.8.2.5`.
- **Cliente 3.8.2.5** com **MelonLoader** configurado.

## Instalação

1. Baixe o arquivo `heroes-reforged-v1.0.0.zip` na aba [Releases](https://github.com/nemesis356/HeroesReforged/releases).
2. Extraia a pasta `heroes-reforged` dentro de `<JondoEmu>\Experimental 3.8.2.5\mods\`, resultando na estrutura abaixo:
   - `mods\heroes-reforged\HeroesReforged.Server.dll`
   - `mods\heroes-reforged\HeroesReforged.Client.dll`
   - `mods\heroes-reforged\manifest.json`
3. Abra `<JondoEmu>\Experimental 3.8.2.5\config\server_settings.json`, adicione `"heroes-reforged"` na lista `"ServerMods"` e remova ou desative `"heroes"` (caso esteja ativo) para evitar conflito.
4. Inicie o servidor e o cliente pelo **Jondo Emulator Launcher** — o servidor publica automaticamente o `HeroesReforged.Client.dll` via `/api/mods` e o launcher sincroniza com o cliente.

> **Nota opcional:** caso não utilize a sincronização do launcher, copie `HeroesReforged.Client.dll` manualmente para `<JondoEmu>\Cliente 3.8.2.5\Mods\`.

## Configurações

As opções abaixo podem ser ajustadas no launcher (ou via `manifest.json` / arquivo de configuração do mod):

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Enabled` | `true` | Ativa o Modo Heróis. |
| `MaxHeroes` | `7` (`1` a `7`) | Número máximo de heróis simultâneos. |
| `ReloadMapOnSwitch` | `false` | Recarrega o mapa ao trocar de personagem. |

## Estrutura do projeto

| Projeto | Alvo | Descrição |
| --- | --- | --- |
| `HeroesReforged.Client` | `net6.0` (MelonLoader) | Mod do cliente (interface da grade de Heróis, atalho `Ctrl+Tab`, estados/buffs e medalhão). |
| `HeroesReforged.Server` | `net10.0` (Server API v2) | Mod do servidor (gerenciamento de personagens/heróis, grupos, combates, quests e `manifest.json`). |

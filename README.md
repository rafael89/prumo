# Prumo

[![CI](https://github.com/rafael89/prumo/actions/workflows/ci.yml/badge.svg)](https://github.com/rafael89/prumo/actions/workflows/ci.yml)
[![Versão](https://img.shields.io/github/v/tag/rafael89/prumo?filter=v*&label=vers%C3%A3o&sort=semver)](https://github.com/rafael89/prumo/tags)
[![Docker Compose](https://img.shields.io/badge/Docker_Compose-ready-2496ED?logo=docker&logoColor=white)](https://docs.docker.com/compose/)

O Prumo é uma aplicação self-hosted para acompanhar sua carteira de investimentos brasileira. Ele reúne posições, documentos da CVM/FNet e análises com IA para ajudar a entender eventos relevantes e planejar novos aportes.

- [Instalação rápida](#instalação-rápida)
- [Configuração](#configuração)
- [Atualização](#atualização)
- [Imagens](#imagens)

## Objetivo

Dar contexto às decisões sobre a carteira sem exigir o acompanhamento manual de cada documento publicado. Importe suas posições, defina as alocações desejadas e use o Radar para revisar o que merece atenção.

## Funcionalidades

- Importação do Relatório Consolidado Mensal da B3 em XLSX, com prévia das alterações e avisos antes da confirmação.
- Cadastro e acompanhamento de carteiras, posições e alocações-alvo.
- Previsão mensal de rendimentos de FIIs, dividendos e juros sobre capital próprio (JCP), com datas e valores por ativo.
- Descoberta e análise de documentos da CVM/FNet, com avaliação do impacto na sua carteira.
- Radar de eventos por prioridade e agrupamento de comunicados sobre a mesma incorporação de FIIs.
- Orientação de aportes com cenários de alocação e registro das compras realizadas.
- Histórico de posições, eventos e análises.
- Tema claro e escuro e modo de privacidade para ocultar valores.
- Integração com Gemini, OpenAI e provedores HTTP de IA.

## Imagens

Na **Visão geral**, compare a alocação atual com as metas e confira os pagamentos previstos para o mês. As telas usam dados fictícios.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/dashboard-dark.png">
  <img src="docs/screenshots/dashboard.png" alt="Visão geral com alocação por classe, rendimentos do mês, alertas do Radar e notícias agrupadas">
</picture>

<details>
<summary><strong>Carteira e prévia da importação da B3</strong></summary>

A prévia da B3 mostra quantos ativos serão adicionados e quantas posições serão atualizadas. Confira os avisos antes de confirmar a importação.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/carteira-dark.png">
  <img src="docs/screenshots/carteira.png" alt="Carteira com dez posições, metas por classe e prévia da B3 com um aviso sobre o Tesouro Direto">
</picture>
</details>

<details>
<summary><strong>Radar e análise de documentos</strong></summary>

Neste exemplo, o Radar mostra no mesmo cartão as datas da incorporação de um FII e do crédito das novas cotas.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/radar-dark.png">
  <img src="docs/screenshots/radar.png" alt="Radar com filtros por prioridade e ativo, um alerta de incorporação e outro de aumento de vacância">
</picture>

Abra o cartão para consultar o documento original e ver a análise da IA, o impacto na carteira e os ativos afetados.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/analise-dark.png">
  <img src="docs/screenshots/analise.png" alt="Análise do fato relevante sobre a incorporação do TERR11 pelo BRUM11, com impacto e ação sugerida">
</picture>
</details>

<details>
<summary><strong>Notícias e rendimentos no celular</strong></summary>

No celular, o Radar e as notícias aparecem primeiro. Em **Rendimentos**, expanda a lista para ver todos os pagamentos do mês. Dividendos e JCP aparecem em linhas separadas, mesmo quando têm a mesma data de pagamento.

<p align="center">
  <img src="docs/screenshots/noticias-mobile-dark.png" alt="Radar e notícias no tema escuro, com dois comunicados de incorporação agrupados" width="45%">
  <img src="docs/screenshots/rendimentos-mobile.png" alt="Rendimentos no tema claro, com dividendos brutos e JCP líquido estimado em linhas separadas" width="45%">
</p>
</details>

## Instalação rápida

Você precisa de [Docker com Compose](https://docs.docker.com/compose/install/).

1. Crie uma pasta para o Prumo e, dentro dela, um arquivo `docker-compose.yml` com este conteúdo:

   ```yaml
   services:
     postgres:
       restart: unless-stopped
       image: postgres:16-alpine
       environment:
         PGDATA: /var/lib/postgresql/data
         POSTGRES_DB: ${POSTGRES_DB:-prumo}
         POSTGRES_USER: ${POSTGRES_USER:-postgres}
         POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:-dev123}
       ports:
         - "127.0.0.1:5432:5432"
       healthcheck:
         test: ["CMD-SHELL", "pg_isready -U $${POSTGRES_USER:-postgres} -d $${POSTGRES_DB:-prumo}"]
         interval: 5s
         timeout: 5s
         retries: 10
       volumes:
         - postgres-data:/var/lib/postgresql

     api:
       restart: unless-stopped
       image: ghcr.io/rafael89/prumo-api:${PRUMO_CHANNEL:-${PRUMO_IMAGE_TAG:-latest}}
       environment:
         ASPNETCORE_ENVIRONMENT: Production
         Database__ApplyMigrations: "true"
         ConnectionStrings__Postgres: Host=postgres;Port=5432;Database=${POSTGRES_DB:-prumo};Username=${POSTGRES_USER:-postgres};Password=${POSTGRES_PASSWORD:-dev123}
         Storage__RootPath: /storage/documents
         AI__Provider: ${AI_PROVIDER:-None}
         Discord__WebhookUrl: ${DISCORD_WEBHOOK_URL:-}
       ports:
         - "127.0.0.1:5200:8080"
       healthcheck:
         test: ["CMD", "curl", "--fail", "--silent", "http://localhost:8080/health"]
         interval: 30s
         timeout: 5s
         retries: 3
         start_period: 20s
       volumes:
         - document-storage:/storage/documents
         - api-logs:/storage/logs/api
       depends_on:
         postgres:
           condition: service_healthy

     worker:
       restart: unless-stopped
       image: ghcr.io/rafael89/prumo-worker:${PRUMO_CHANNEL:-${PRUMO_IMAGE_TAG:-latest}}
       environment:
         DOTNET_ENVIRONMENT: Production
         ConnectionStrings__Postgres: Host=postgres;Port=5432;Database=${POSTGRES_DB:-prumo};Username=${POSTGRES_USER:-postgres};Password=${POSTGRES_PASSWORD:-dev123}
         Storage__RootPath: /storage/documents
         AI__Provider: ${AI_PROVIDER:-None}
         AI__ApiKey: ${AI_API_KEY:-${GEMINI_API_KEY:-}}
         AI__Endpoint: ${AI_ENDPOINT:-}
         AI__Model: ${AI_MODEL:-gemini-3.5-flash-lite}
         AI__ContributionModel: ${AI_CONTRIBUTION_MODEL:-}
         AI__FallbackModel: ${AI_FALLBACK_MODEL:-gemini-3.1-flash-lite}
         Discord__WebhookUrl: ${DISCORD_WEBHOOK_URL:-}
       volumes:
         - document-storage:/storage/documents
         - worker-logs:/storage/logs/worker
       depends_on:
         api:
           condition: service_healthy

     frontend:
       restart: unless-stopped
       image: ghcr.io/rafael89/prumo-frontend:${PRUMO_CHANNEL:-${PRUMO_IMAGE_TAG:-latest}}
       ports:
         - "5273:80"
       depends_on:
         - api

   volumes:
     postgres-data:
     document-storage:
     api-logs:
     worker-logs:
   ```

   Na mesma pasta, crie um arquivo `.env` usando o [.env.example](.env.example) como referência.

2. Edite o `.env` e altere `POSTGRES_PASSWORD`. A configuração de IA é opcional.

3. Baixe as imagens e inicie os serviços:

   ```sh
   docker compose up -d
   ```

4. Acesse [http://localhost:5273](http://localhost:5273), crie uma carteira e importe suas posições ou cadastre os ativos manualmente.

O Compose inicia o frontend, a API, o worker e o PostgreSQL. As migrações do banco são aplicadas automaticamente. Dados e documentos ficam em volumes Docker.

## Configuração

As opções mais comuns estão no [.env.example](.env.example):

| Variável | Uso |
| --- | --- |
| `POSTGRES_PASSWORD` | Senha do banco de dados. Altere antes de iniciar. |
| `AI_PROVIDER` | `None` (padrão), `Gemini`, `OpenAI` ou `Http`. |
| `AI_API_KEY` | Chave do provedor. `GEMINI_API_KEY` também é aceita como alternativa. |
| `AI_MODEL` | Modelo padrão para documentos e demais análises. |
| `AI_CONTRIBUTION_MODEL` | Modelo Gemini exclusivo para aportes, incluindo proposta e revisão. Se ausente ou vazio, usa `AI_MODEL`. |
| `AI_FALLBACK_MODEL` | Modelo alternativo, quando aplicável ao provedor. |
| `AI_ENDPOINT` | URL HTTP(S) do provedor `Http`. |
| `DISCORD_WEBHOOK_URL` | Webhook opcional para notificações de logs. |

Ao trocar de provedor, ajuste também os modelos. O provedor `Http` exige `AI__Endpoint` no ambiente do worker. A integração OpenAI atende à análise documental; nesse caso, a orientação de aportes usa o motor de regras.

Gemini é o único provedor validado em uso até o momento. OpenAI e HTTP possuem suporte implementado, mas ainda não foram testados em uso.

O Prumo foi pensado para uso pessoal em rede privada e ainda não possui autenticação de usuários. Para acesso remoto, proteja o frontend com VPN ou um proxy com autenticação e HTTPS. Não exponha o banco nem a API diretamente à internet.

## Atualização

Baixe as imagens mais recentes e recrie os serviços:

```sh
docker compose pull
docker compose up -d
```

O Compose recria os serviços quando necessário e mantém os volumes. As migrações são aplicadas automaticamente na inicialização da API. Faça backup dos dados antes de atualizar.

### Canais de atualização

Defina `PRUMO_CHANNEL` no `.env` e execute os dois comandos acima para trocar de canal. A opção vale para API, worker e frontend.

| Valor | Imagens recebidas |
| --- | --- |
| `latest` (padrão) | Última versão estável publicada |
| `edge` | Alterações da `main` que passaram pela CI |
| `1.8.0` (exemplo) | Versão específica publicada, sem o prefixo `v` |

Se você copiou um Compose anterior, atualize as três linhas `image` conforme o exemplo acima. Sem `PRUMO_CHANNEL`, o novo Compose ainda aceita `PRUMO_IMAGE_TAG`. No Compose do repositório, as variáveis `PRUMO_*_IMAGE` têm precedência para permitir deploy por digest.

O rodapé de `edge` mostra a última versão estável presente no histórico e a contagem de commits posteriores, por exemplo `v1.7.0-dev.3`. Passe o cursor sobre Edge para ver o commit. Esse canal não consulta atualizações estáveis. Faça backup antes de mudar de canal, pois voltar a uma imagem anterior não desfaz migrações do banco.

### Publicação

O deploy automático usa `edge` e fixa as imagens pelo digest da publicação. No servidor de desenvolvimento, defina também `PRUMO_CHANNEL=edge` no `.env` para que execuções manuais do Compose usem o mesmo canal. Alterações apenas na documentação ou nos testes não geram imagens. Mudanças de backend também atualizam o frontend para manter a versão do rodapé em dia.

Na transição para esse fluxo, o primeiro push da alteração na `main` cria as imagens `edge`. A tag Docker `latest` mantém o conteúdo anterior até a primeira publicação estável. Para publicar, escolha um commit da `main` que já inclua o novo workflow e use uma versão inédita:

```sh
git tag -a v1.8.0 -m "Release v1.8.0"
git push origin v1.8.0
```

A CI testa e publica os três serviços com a versão numérica. Apenas a maior versão estável atualiza `latest`. Uma tag em um commit anterior não altera o deploy de `edge`. Para reconstruir todos os serviços de `edge`, execute o workflow CI manualmente na `main`.

# ADR-110 — Atualizar o Jira ao exibir a lista Hoje e abrir tarefas

| Campo | Valor |
|---|---|
| **Status** | Aceito |
| **Implementação** | Implementado |
| **Relações** | revisa [ADR-045](045-jira-issue-como-contexto-da-tarefa.md) |

## Contexto

O status salvo na lista Hoje envelhece até que alguém atualize a issue manualmente.

## Decisão

Ao exibir ou reativar Hoje e ao abrir os detalhes de uma tarefa em andamento,
consultar issues com retrato vencido em segundo plano. Compartilhar o intervalo
por issue e o limite por minuto no desktop. Exibir o retrato salvo imediatamente
e preservá-lo quando a consulta falhar. A consulta manual continua imediata.

Os gatilhos são eventos da interface. A lista pode mostrar o status anterior até
a próxima ativação se ficar aberta continuamente.

Ver [guia do Jira](../../features/jira.md) para os limites e o comportamento.

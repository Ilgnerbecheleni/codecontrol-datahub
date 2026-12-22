# CodeControl.Reporting

Relatórios programados (etapa 8). Roda no motor (serviço do Windows ou modo integrado).

- `ReportEngine`: agendador (a cada 30 s), "gerar agora" (`IReportRuntime`, também pelo pipe), retomada de
  gerações perdidas e guarda dos arquivos pelo prazo do relatório.
- `ReportGenerator`: PDF (resumo por variável e médias por intervalo, escritor próprio `SimplePdfWriter`),
  XLSX e CSV (mesmos escritores da exportação manual).
- `ReportDatabase`: `reports.db` com as gerações e o último horário atendido de cada relatório.
- E-mail com anexo pela fila do módulo de alarmes (`INotificationQueue`).

Sem bibliotecas novas.

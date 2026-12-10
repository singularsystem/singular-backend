# Coleção Bruno — Singular System

Pasta `Modulo 4 - Pagamento Kiwify` testa o webhook de checkout, o provisionamento automático e o painel de auditoria.

## Preparação

1. Abra esta pasta (`bruno/`) no Bruno (Open Collection).
2. Selecione o ambiente **Local** ou **Producao** e preencha em `environments/`:
   - `webhookToken`: valor de `Checkout__Kiwify__WebhookToken` do backend.
   - `adminEmail` / `adminPassword`: conta com role `Admin`.
3. Não versione credenciais reais. Se for commitar a pasta, mantenha os placeholders.

## Como a assinatura funciona

O Kiwify envia `?signature=<HMAC-SHA1 hex>` calculado sobre o corpo bruto, com o token do webhook como chave.
Os requests da pasta `01 - Webhook` calculam isso sozinhos num script de pré-requisição (biblioteca `crypto-js`,
já embutida no Bruno, funciona em Safe Mode e Developer Mode), usando `webhookToken` e o corpo exato enviado.
Não é preciso gerar a assinatura à mão. Os requests de painel usam `auth: inherit`, que exige Bruno 2.x ou superior.

Cada request gera um `order_id` novo (`bru-<timestamp>`) para não colidir com testes anteriores.
Os de idempotência e de fluxo encadeado reutilizam o `order_id` guardado nas variáveis de runtime.

## Ordem sugerida

1. `00 - Autenticacao / Login admin`: grava `adminToken`.
2. `01 - Webhook`, nesta ordem:
   - `01 Compra aprovada Standard (Fluxo 1)`
   - `02 Reenvio duplicado (idempotencia)`
   - `03 Upgrade para Golden (Fluxo 2)`
   - `04 Cancelamento (suspensao)`
   - `05 Recompra apos suspensao (reativacao)`
   - `06 Renovacao`
   - `07 Compra plano Empresa` (`SchoolAdmin` + `MaxUsers`) e `15 Compra aprovada Golden (Fluxo 1)` (`AutonomousProfessional + Teacher`)
   - demais casos de segurança e borda (`08` a `14`).
3. Aguarde 5 a 10 s entre o webhook e a consulta, pois o provisionamento roda em job Hangfire.
4. `02 - Painel de Auditoria`: listar eventos, ver cadeia, payload e reprocessar.
5. `03 - Primeiro Acesso`: reenvio autenticado (`resend-first-access`), reenvio público sem login (`first-access/resend`) e conclusão de senha (`complete-first-access`).
6. `05 - Recuperacao de Senha`: pedido público (`forgot-password`), redefinição com token (`reset-password-with-token`) e caso de token inválido (400).

## Pré-requisitos no backend

- `Checkout__Kiwify__WebhookToken` e `Checkout__Audit__EncryptionKey` definidos (sem eles o boot aborta).
- `CheckoutProductPlanMap` com os produtos `kiwify-plan-standard`, `kiwify-plan-golden`, `kiwify-plan-empresa`
  (já semeados pela migration `AddCheckoutModule`). Troque pelos IDs reais do Kiwify quando criar os produtos.
- Para ver o e-mail de boas-vindas: Resend/SMTP configurado e `FRONTEND_URL` correto.

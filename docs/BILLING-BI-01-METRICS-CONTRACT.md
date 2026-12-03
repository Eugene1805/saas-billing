# BILLING-BI-01 — Contrato de Métricas Económicas de Clínica (BI-D04, BI-D05 y BI-D07-BILLING)

## 1. Cobros Registrados por Especialista (`BI-D04`)

- **Ruta HTTP:** `GET /v1/metrics/clinic/payments`
- **Rol permitido:** `ADMIN_CLINICA` con `tenant_id` en el JWT.
- **Contexto de tenant:** Aislamiento estricto por `tenant_id` del token autenticado (ningún parámetro del cliente cambia el tenant).
- **Parámetros opcionales:** `fromDateGmt6` y `toDateGmt6` (`yyyy-MM-dd`, `fromDateGmt6 <= toDateGmt6`).
- **Identificador de KPI (`kpiKey`):** `RECORDED_PAYMENTS`.
- **Unidad de medida:** `decimal` en MXN redondeado a 2 decimales (`MidpointRounding.AwayFromZero` vía `MoneyHelper.RoundMxn`).
- **Semántica temporal:** `PatientPayment.PaidAtUtc` filtrado en límites UTC semiabiertos GMT-6 `[from 06:00:00Z, to+1d 06:00:00Z)`.
- **Atribución histórica:** Usa `PatientPayment.SpecialistId` (columna `specialist_id uuid NOT NULL` proveniente del `EncounterChargeSheet` al momento del pago). No infiere ni sustituye por el responsable vigente del expediente.
- **Métodos conservados:** `EFECTIVO`, `TARJETA`, `TRANSFERENCIA` (serializados en camelCase como `efectivo`, `tarjeta`, `transferencia`).

## 2. Estado e Importe de Cortes (`BI-D05`)

- **Ruta HTTP:** `GET /v1/metrics/clinic/cuts`
- **Rol permitido:** `ADMIN_CLINICA` con `tenant_id` en el JWT.
- **Parámetros opcionales:** `fromDateGmt6` y `toDateGmt6` (`yyyy-MM-dd`, `fromDateGmt6 <= toDateGmt6`).
- **Identificador de KPI (`kpiKey`):** `CUTS_STATUS`.
- **Campos:** `totalCuts`, `preparadoCount`, `observadoCount`, `confirmadoCount`, `confirmedAmountMxn`, `observedAmountMxn`, `preparadoAmountMxn`.
- **Semántica temporal de `CutQueryFilter`:** Filtra por **solapamiento del periodo de negocio** del corte (`[SpecialistCut.PeriodStartGmt6, SpecialistCut.PeriodEndGmt6]`):
  - `FromDateGmt6` -> `PeriodEndGmt6 >= fromDate`
  - `ToDateGmt6` -> `PeriodStartGmt6 <= toDate`
  No filtra por `PreparedAtUtc` ni `ConfirmedAtUtc`.

## 3. Bloqueo `BI-D07-BILLING` y Riesgos Preexistentes de `LocalTenantBillingAccessAdapter`

- **Estado acreditado:** En la inspección de `saas-platform` (`develop`, `0c44fcfe`) y `saas-billing` (`feature/billing-bi-metrics`, `58277fc8`), `Platform` **no expone** `UsesBilling` (ni ningún flag equivalente de habilitación de módulo) en sus contratos HTTP ni en gRPC (`TenantAccessService.GetTenantAccessState`).
- En `saas-billing`, `ITenantBillingAccessPort` solo cuenta con `LocalTenantBillingAccessAdapter` (`Platform:Tenants` en configuración local, con respaldo estático de 4 clínicas demo).
- **Decisión de cumplimiento:** No se modifica `Platform` sin autorización, no se asume `UsesBilling=true` para todos los tenants, y no se usan datos demo como fuente autoritativa en producción. La aplicabilidad (`NOT_APPLICABLE` vs `AVAILABLE`) queda **bloqueada (`BI-D07-BILLING`)** hasta contar con un contrato autoritativo en Platform.
- **Riesgos preexistentes documentados sobre `LocalTenantBillingAccessAdapter` (para otros casos de uso de Billing):**
  1. `DependencyInjection.cs` registra `LocalTenantBillingAccessAdapter` incondicionalmente sin validar `Platform:Mode`.
  2. Si `Platform:Tenants` está vacío, cae en 4 tenants demo hardcodeados (`Norte`, `Valle`, `Aurora`, `Sur`).
  3. Tenants recién aprovisionados ausentes en configuración reciben `404 TENANT_NOT_FOUND`.
  4. Cambios de estado operativo (`ACTIVA`/`SUSPENDIDA`) o `UsesBilling` en Platform no se reflejan en vivo sin reiniciar el servicio.

## 4. Ejemplos JSON Sintéticos

### `GET /v1/metrics/clinic/payments` — `AVAILABLE` con datos

```json
{
  "kpiKey": "RECORDED_PAYMENTS",
  "status": "AVAILABLE",
  "data": {
    "totalMxn": 2750.50,
    "paymentCount": 3,
    "byMethod": {
      "efectivo": 900.50,
      "tarjeta": 1200.00,
      "transferencia": 650.00
    },
    "bySpecialist": [
      {
        "specialistId": "20000000-0000-0000-0000-000000000011",
        "paymentCount": 2,
        "totalMxn": 2100.50,
        "byMethod": {
          "efectivo": 900.50,
          "tarjeta": 1200.00,
          "transferencia": 0
        }
      },
      {
        "specialistId": "20000000-0000-0000-0000-000000000022",
        "paymentCount": 1,
        "totalMxn": 650.00,
        "byMethod": {
          "efectivo": 0,
          "tarjeta": 0,
          "transferencia": 650.00
        }
      }
    ]
  },
  "evaluatedAtGmt6": "2026-12-02T20:05:00-06:00",
  "periodStartGmt6": "2026-11-01",
  "periodEndGmt6": "2026-11-30",
  "reason": null
}
```

### `GET /v1/metrics/clinic/payments` — `AVAILABLE` con cero real

```json
{
  "kpiKey": "RECORDED_PAYMENTS",
  "status": "AVAILABLE",
  "data": {
    "totalMxn": 0,
    "paymentCount": 0,
    "byMethod": {
      "efectivo": 0,
      "tarjeta": 0,
      "transferencia": 0
    },
    "bySpecialist": []
  },
  "evaluatedAtGmt6": "2026-12-02T20:05:00-06:00",
  "periodStartGmt6": "2025-01-01",
  "periodEndGmt6": "2025-01-31",
  "reason": null
}
```

### `GET /v1/metrics/clinic/cuts` — `AVAILABLE` con datos

```json
{
  "kpiKey": "CUTS_STATUS",
  "status": "AVAILABLE",
  "data": {
    "totalCuts": 3,
    "preparadoCount": 1,
    "observadoCount": 1,
    "confirmadoCount": 1,
    "confirmedAmountMxn": 1200.00,
    "observedAmountMxn": 850.00,
    "preparadoAmountMxn": 450.25
  },
  "evaluatedAtGmt6": "2026-12-02T20:05:00-06:00",
  "periodStartGmt6": "2026-11-01",
  "periodEndGmt6": "2026-11-30",
  "reason": null
}
```

### `NOT_APPLICABLE` (`UsesBilling == false`)

```json
{
  "kpiKey": "RECORDED_PAYMENTS",
  "status": "NOT_APPLICABLE",
  "data": null,
  "evaluatedAtGmt6": "2026-12-02T20:05:00-06:00",
  "periodStartGmt6": null,
  "periodEndGmt6": null,
  "reason": "Esta clínica no tiene Billing habilitado (CU-16 A2)."
}
```

### `503 Service Unavailable` (`PLATFORM_UNAVAILABLE`)

```json
{
  "type": "https://tools.ietf.org/html/rfc7231#section-6.6.4",
  "title": "PLATFORM_UNAVAILABLE",
  "status": 503,
  "detail": "No fue posible validar el estado operativo de la clínica con Platform.",
  "instance": "/v1/metrics/clinic/payments",
  "code": "PLATFORM_UNAVAILABLE"
}
```

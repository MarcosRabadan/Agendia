# Catálogo de códigos de error de la API

Todas las respuestas de error siguen la forma:

```json
{ "code": "...", "message": "...", "traceId": "...", "errors": { } }
```

- `code`: identificador estable y legible por máquina. El frontend debe ramificar por `code`, no por `message`.
- `message`: texto en inglés orientado al dev (barrido #274).
- `traceId`: correlación de la petición (ver `X-Correlation-Id`).
- `errors`: solo en validaciones (`VALIDATION_ERROR`), mapa `campo -> [mensajes]`.

El mapeo vive en `ExceptionHandlingMiddleware`. Las excepciones tipadas heredan de
`DomainException` (en `MRC.Agendia.Domain.Exceptions`) y llevan su propio `Code`.

> **Sobre el 401.** Agendia no autentica **usuarios**: los tokens de usuario los emite
> Harmony (ver [contrato de token](harmony-token-contract.md)) y un token ausente,
> caducado o mal firmado lo rechaza el middleware de JWT Bearer con un 401 sin cuerpo,
> antes de llegar al middleware de excepciones. La **única** excepción es la
> autenticación **máquina-a-máquina** (`POST /api/auth/service-token`, ver
> [contrato de servicio](service-auth-contract.md)): unas credenciales de servicio
> inválidas devuelven un 401 **con cuerpo** y `code` `INVALID_SERVICE_CREDENTIALS`.

## Genéricos / transversales

| Code | HTTP | Cuándo |
|---|---|---|
| `VALIDATION_ERROR` | 400 | FluentValidation falló (incluye `errors`). |
| `BAD_REQUEST` | 400 | `InvalidOperationException`/`ArgumentException` sin tipar (reglas varias). |
| `INVALID_SERVICE_CREDENTIALS` | 401 | `InvalidServiceCredentialsException`: credenciales M2M inválidas (clientId desconocido, secreto incorrecto o cliente deshabilitado) en `POST /api/auth/service-token`. Mensaje uniforme para no filtrar qué clientId existe. |
| `FORBIDDEN` | 403 | Autenticado pero sin permiso sobre el recurso (cross-tenant). |
| `NOT_FOUND` | 404 | Recurso no encontrado sin tipar (fallback heredado). |
| `INTERNAL_ERROR` | 500 | Excepción no controlada. |

> **Fechas de agenda: hora de pared, sin zona (#290).** El inicio/fin de una cita y el rango
> de un bloqueo de empleado (time-off) son **hora de pared** en la zona del negocio
> (`Scheduling:TimeZone`), no instantes UTC. Deben enviarse **sin sufijo de zona**:
> `"2026-09-01T09:00:00"`. Un valor con `Z` o con offset (`+02:00`) se rechaza con 400
> `VALIDATION_ERROR` y el campo señalado en `errors`, tanto en el body (`POST`/`PUT
> /api/Appointment`, `POST /api/employees/{id}/time-off`) como en la query
> (`GET /api/Appointment/business/{id}?startDate=&endDate=`). El motivo es que `"09:00Z"`
> designa otro momento que las 09:00 en Madrid: aceptarlo llevaba a reservar a una hora
> distinta de la pedida. Esto **no** afecta a los filtros que sí son instantes UTC, como
> `from`/`to` de `GET /api/admin/audit-logs`, donde la zona es correcta.

## Dominio — recursos no encontrados (404)

| Code | Excepción |
|---|---|
| `BUSINESS_NOT_FOUND` | `BusinessNotFoundException` |
| `EMPLOYEE_NOT_FOUND` | `EmployeeNotFoundException` |
| `SERVICE_NOT_FOUND` | `ServiceNotFoundException` |
| `APPOINTMENT_NOT_FOUND` | `AppointmentNotFoundException` |
| `APPOINTMENT_SERIES_NOT_FOUND` | `AppointmentSeriesNotFoundException` |
| `WAITLIST_ENTRY_NOT_FOUND` | `WaitlistEntryNotFoundException` |
| `SCHEDULE_TEMPLATE_NOT_FOUND` | `ScheduleTemplateNotFoundException` |
| `SCHEDULE_OVERRIDE_NOT_FOUND` | `ScheduleOverrideNotFoundException` |
| `HOLIDAY_NOT_FOUND` | `HolidayNotFoundException` |

> **`BUSINESS_NOT_FOUND` cubre también operar sobre un negocio y colgarle recursos (#346, #365).**
> Los endpoints que reciben el `businessId` en la petición (`POST` de plantilla/excepción/
> generación de horario, preview, alta de empleado o de servicio, estadísticas, aviso de retraso,
> listado de citas por rango), el `PUT`/`DELETE` de servicio, plantilla y excepción, y el
> `PUT` de negocio y de política de cancelación comprueban que el negocio **exista y no esté dado
> de baja**. Antes no lo comprobaba nadie: para un `Admin` —y el token M2M lleva rol `Admin`, así
> que es el camino del aprovisionamiento— un `businessId` inexistente llegaba al INSERT y salía
> como **500** por violación de clave ajena, y uno soft-deleted no daba error ninguno y dejaba el
> recurso huérfano. En la política de cancelación ese huérfano además **sobrevivía al restore**,
> así que un negocio reabierto volvía regido por tramos escritos mientras estaba de baja. La
> distinción con el 403 se mantiene: **404 si el negocio no existe, 403 si existe y no es tuyo.**
>
> **Una excepción, a propósito.** La **autorización** de las operaciones sobre una **serie** de
> citas no lo comprueba (#365): una cita sobrevive a que sus padres estén soft-deleted por
> decisión de #292/#332, y exigirlo aquí dejaba cancelar las clases una a una pero no la clase
> semanal entera. Ahí el `businessId` se resuelve de una cita que existe, así que no hay id
> obsoleto que atrapar.
>
> Eso desbloquea **cancelar y borrar** la serie, **no moverla**: `POST .../series/{id}/move`
> revalida cada ocurrencia con el validador de agenda, que resuelve el negocio por el
> repositorio **filtrado** y lanza `BUSINESS_NOT_FOUND` por su cuenta. Así que mover la serie de
> un negocio dado de baja **sigue devolviendo 404**, y es la forma buscada: cerrar una academia
> significa cerrar lo reservado, no reprogramarlo a fechas nuevas.

## Dominio — reglas de negocio (400)

| Code | Excepción | Cuándo |
|---|---|---|
| `SCHEDULE_TEMPLATES_OVERLAP` | `TemplatesOverlapException` | Plantillas de horario con fechas solapadas. |
| `DUPLICATE_DEFAULT_SCHEDULE_TEMPLATE` | `DuplicateDefaultScheduleTemplateException` | El negocio ya tiene una plantilla por defecto (#307). Lo garantiza el índice único filtrado `IX_ScheduleTemplate_OneDefaultPerBusiness`; `UnitOfWork` traduce la violación 23505 a este código en vez de dejarla salir como 500. |
| `SCHEDULE_OVERRIDE_CONFLICT` | `ScheduleOverrideConflictException` | Ya existe una excepción de horario para esa fecha en el negocio. Lo garantiza el índice único `IX_ScheduleOverride_BusinessId_Date`; `UnitOfWork` traduce la violación 23505 a este código en vez de dejarla salir como 500 (#344), así que ganar o perder la carrera contra el pre-check es indistinguible desde fuera. |
| `SCHEDULE_YEAR_ALREADY_EXISTS` | `ScheduleAlreadyExistsForYearException` | Se intenta generar el horario de un año que el negocio ya tiene configurado sin confirmar el reemplazo. Reenviar con `replaceExisting: true` para rehacerlo. |
| `APPOINTMENT_OUTSIDE_SCHEDULE` | `AppointmentOutsideScheduleException` | La cita cae en día cerrado o fuera de las franjas abiertas. |
| `APPOINTMENT_CONFLICT` | `AppointmentConflictException` | Se supera la capacidad (`MaxConcurrentAppointments`) del empleado. También al **restaurar** una cita futura cuya franja se ocupó mientras estaba borrada (#294): se rechaza en vez de crear overbooking silencioso. |
| `INVALID_APPOINTMENT_TIME` | `InvalidAppointmentTimeException` | Fechas de la cita ausentes, invertidas o en el pasado. |
| `INVALID_APPOINTMENT_STATUS_TRANSITION` | `InvalidAppointmentStatusTransitionException` | Se intenta cambiar el estado de una cita que ya está en un estado final (Completed/NoShow/Cancelled). |
| `EMPLOYEE_INACTIVE` | `EmployeeInactiveException` | El empleado seleccionado está inactivo. |
| `SERVICE_EMPLOYEE_MISMATCH` | `ServiceEmployeeMismatchException` | El servicio y el empleado pertenecen a negocios distintos. |
| `APPOINTMENT_DURATION_MISMATCH` | `AppointmentDurationMismatchException` | La duración de la cita no coincide con la del servicio. |
| `CANCELLATION_WINDOW_ELAPSED` | `CancellationWindowElapsedException` | Un cliente intenta cancelar/reprogramar su cita pasada la ventana de antelación del negocio (solo self-service; el personal no la sufre). Con política por tramos (#270) es el tramo `NotAllowed`: el mensaje cita la antelación que habría hecho falta. |
| `SLOT_HAS_CAPACITY` | `SlotHasCapacityException` | Al apuntarse a la lista de espera, la franja todavía tiene hueco (reserva directa). |
| `DUPLICATE_WAITLIST_ENTRY` | `DuplicateWaitlistEntryException` | El cliente ya está en la lista de espera de esa franja. |
| `SLOT_ON_HOLD` | `SlotOnHoldException` | Una plaza de la franja está reservada temporalmente para un cliente de la lista de espera (#268). El hold retiene **una plaza, no la franja**: solo salta cuando ya no quedan plazas libres al margen de las retenidas (#308). Un hold nominal cuenta contra su empleado; uno de "cualquier empleado", contra el total del negocio. |
| `EMPLOYEE_UNAVAILABLE` | `EmployeeUnavailableException` | Se intenta reservar o mover una cita sobre un empleado dentro de un bloqueo suyo (time-off, #271). |
| `EMPLOYEE_TIME_OFF_NOT_FOUND` | `EmployeeTimeOffNotFoundException` | El bloqueo de agenda no existe o no pertenece a ese empleado (404). |

## Idempotencia de reserva (#266)

Estos tres no vienen de una excepción de dominio: los emite directamente el
`IdempotencyFilter` (capa API) cuando la petición trae cabecera `Idempotency-Key`. El
cuerpo tiene el mismo formato (`code`/`message`/`traceId`).

| Código | HTTP | Cuándo |
|--------|------|--------|
| `IDEMPOTENCY_KEY_INVALID` | 400 | La cabecera `Idempotency-Key` supera la longitud máxima. |
| `IDEMPOTENT_REQUEST_IN_PROGRESS` | 409 | Una petición idéntica con esa misma clave sigue en curso (reintento concurrente). |
| `IDEMPOTENCY_KEY_REUSED` | 409 | Esa clave ya se usó para una petición con **otro** cuerpo. |

## Códigos de omisión de serie (dentro de una respuesta 200)

Las operaciones de serie —`POST /api/Appointment/series` y
`POST /api/Appointment/series/{seriesId}/move`— responden **200 aunque no hayan podido con
todas las ocurrencias**: lo que no cabe se devuelve en `skipped[]` en vez de tumbar la
petición. **Un 200 no significa que se hayan creado (o movido) todas**, y un cliente que
ignore `skipped[]` le dirá al alumno que su clase semanal está programada hasta diciembre
cuando faltan tres viernes.

```json
{
  "seriesId": "0198f3a1-7c4e-7b2a-9f01-2c3d4e5f6a7b",
  "created": [ /* AppointmentDto, las que sí se reservaron */ ],
  "skipped": [
    { "date": "2027-02-01", "code": "RECURRENCE_MONTH_WITHOUT_DAY", "reason": "Month 2027-02 does not have day 31." },
    { "date": "2027-03-31", "code": "APPOINTMENT_CONFLICT", "reason": "The employee already has another appointment overlapping this time." }
  ]
}
```

La respuesta de `move` es igual con `moved[]` en lugar de `created[]`. Cada omisión lleva un
`code` para **ramificar** y un `reason` legible para mostrar.

### Propios de la recurrencia

No son códigos de excepción: no salen nunca en un 4xx y solo existen aquí.

| Código | Operación | Cuándo | Qué fecha lleva |
|--------|-----------|--------|-----------------|
| `RECURRENCE_MONTH_WITHOUT_DAY` | crear | Serie mensual el día N y ese mes no lo tiene (el 31 en febrero). | **El día 1 de ese mes**, no el día pedido. Pintarla en crudo dice "no se pudo el 1 de febrero" cuando se había pedido el 31. |
| `RECURRENCE_LIMIT_REACHED` | crear | El patrón produjo más de 366 fechas (`RecurrenceExpander.MaxOccurrences`). Las que pasan del tope se reportan **una a una**, no como un único aviso. | La fecha descartada. |
| `RECURRENCE_DAY_ALREADY_PASSED` | crear | El día del mes pedido ya había pasado cuando arranca la serie. | La fecha candidata de ese mes. |
| `SERIES_MOVE_TARGET_COLLISION` | mover | La ocurrencia aterriza encima de **otra de la misma serie**, no de una cita ajena (#194). Es un efecto del orden en que se mueven: con un desplazamiento uniforme el estado final no se solapa, así que suele bastar reintentar. | La fecha **original** de la ocurrencia. |

Los tres `RECURRENCE_*` solo pueden aparecer al **crear** —los produce la expansión del
patrón, que `move` no ejecuta— y `SERIES_MOVE_TARGET_COLLISION` solo al **mover**.

### Reutilizados del catálogo de errores

Los mismos códigos de la tabla de 400, aquí dentro de un 200 y referidos a **una fecha**, no a
la petición. Pueden aparecer en las **dos** operaciones.

| Código | Cuándo, en una ocurrencia concreta |
|--------|------------------------------------|
| `INVALID_APPOINTMENT_TIME` | La ocurrencia cae en el pasado (típico de la primera fecha, hoy, con la hora ya pasada). |
| `APPOINTMENT_OUTSIDE_SCHEDULE` | Ese día el negocio está cerrado, o la clase cruza el descanso entre turnos. |
| `EMPLOYEE_UNAVAILABLE` | El profesor tiene un bloqueo de agenda ese día (#271). |
| `APPOINTMENT_CONFLICT` | No queda capacidad libre en esa franja. |
| `SLOT_ON_HOLD` | La franja está retenida para un alumno de la lista de espera (#268). |

> **Esta segunda lista es abierta.** Desde #291 el criterio está invertido a propósito: se
> enumeran los fallos que tumban la petición entera (`RecurringAppointmentService.IsRequestLevel`)
> y **todo lo demás degrada a omisión reportada**. Cualquier excepción de dominio nueva que
> lance el validador aparecerá en `skipped[]` sin que nadie lo decida. **El cliente debe tratar
> un `code` desconocido mostrando su `reason` tal cual**, nunca descartando la entrada.

Lo que **sí** tumba la petición entera, con su 4xx de siempre, porque es un problema de la
petición y no de una fecha: `SERVICE_NOT_FOUND`, `EMPLOYEE_NOT_FOUND`, `BUSINESS_NOT_FOUND`,
`APPOINTMENT_SERIES_NOT_FOUND`, `EMPLOYEE_INACTIVE`, `SERVICE_EMPLOYEE_MISMATCH` y
`APPOINTMENT_DURATION_MISMATCH`.

### Lo que NO aparece en `skipped[]`

- Las fechas del patrón que caen **fuera de la ventana pedida** (después de `until`): no se
  pidieron, así que no se pierde nada.
- Al mover, las ocurrencias **pasadas o ya terminadas** (canceladas, completadas, no-show): no
  se mueven —el histórico se deja intacto— y tampoco se reportan.

## Cómo añadir un código nuevo

1. Crea la excepción en `MRC.Agendia.Domain.Exceptions` heredando de `NotFoundException` (→404) o de `DomainException` (→400), con su `Code`.
2. Lánzala desde el servicio/validador correspondiente (no uses las builtin).
3. El middleware ya la mapea por su tipo base; añade aquí la fila del catálogo.
4. Si la lanza el validador de citas, mira si además puede salir en `skipped[]` de una serie: todo lo que no esté en `RecurringAppointmentService.IsRequestLevel` degrada a omisión reportada (#291) y tiene que entrar también en esa tabla.

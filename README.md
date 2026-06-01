# Практическое занятие 4

Учебная веб-служба на ASP.NET Core моделирует бронирование переговорки как процесс из нескольких шагов. Состояние хранится в памяти по `processKey`, повторная доставка определяется по `idempotencyKey`, а `correlationId` попадает в ответы и журналы.

## Машина состояний

События отправляются в `POST /booking/events`.

| Событие | Переход |
| --- | --- |
| `AcceptRequest` | `New -> RequestAccepted` |
| `ReserveRoom` | `RequestAccepted -> RoomReserved` |
| `NotifyOwner` | `RoomReserved -> OwnerNotified` |
| `ConfirmBooking` | `OwnerNotified -> Confirmed` |

Если событие `NotifyOwner` приходит с `"failStep": true`, сервис моделирует сбой следующего шага и выполняет компенсацию `ReleaseRoom`: признак резервирования комнаты сбрасывается, состояние становится `Compensated`, счётчик компенсаций увеличивается.

## Запуск

```powershell
dotnet run
```

По умолчанию сервис слушает адрес из вывода `dotnet run`, обычно `http://localhost:5000` или `http://localhost:5xxx`.

Чтобы зафиксировать порт для показа преподавателю:

```powershell
$env:ASPNETCORE_URLS="http://localhost:5000"; dotnet run
```

## Примеры для демонстрации

Откройте второй PowerShell и выполните команды.

### Успешный сценарий

```powershell
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-101-2026-05-19-10","idempotencyKey":"evt-1","correlationId":"demo-ok","event":"AcceptRequest"}'
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-101-2026-05-19-10","idempotencyKey":"evt-2","correlationId":"demo-ok","event":"ReserveRoom"}'
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-101-2026-05-19-10","idempotencyKey":"evt-3","correlationId":"demo-ok","event":"NotifyOwner"}'
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-101-2026-05-19-10","idempotencyKey":"evt-4","correlationId":"demo-ok","event":"ConfirmBooking"}'
Invoke-RestMethod http://localhost:5000/booking/room-101-2026-05-19-10
```

### Повторная доставка

Повторите уже обработанное событие с тем же `idempotencyKey`. Состояние не изменится, в ответе будет `duplicate: true`, в журнале будет `action=duplicate_delivery`.

```powershell
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-101-2026-05-19-10","idempotencyKey":"evt-4","correlationId":"demo-repeat","event":"ConfirmBooking"}'
```

### Сбой и компенсация

```powershell
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-202-2026-05-19-11","idempotencyKey":"bad-1","correlationId":"demo-fail","event":"AcceptRequest"}'
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-202-2026-05-19-11","idempotencyKey":"bad-2","correlationId":"demo-fail","event":"ReserveRoom"}'
Invoke-RestMethod http://localhost:5000/booking/events -Method Post -ContentType "application/json" -Body '{"processKey":"room-202-2026-05-19-11","idempotencyKey":"bad-3","correlationId":"demo-fail","event":"NotifyOwner","failStep":true,"failReason":"notification gateway is unavailable"}'
Invoke-RestMethod http://localhost:5000/booking/room-202-2026-05-19-11
```

В состоянии процесса будет видно `state: Compensated`, `reservedRoom: false`, а в истории будет запись о компенсации.

### Health checks

```powershell
Invoke-RestMethod http://localhost:5000/health/live
Invoke-RestMethod http://localhost:5000/health/ready
```

Показ критической деградации готовности:

```powershell
Invoke-RestMethod http://localhost:5000/admin/degradation/true -Method Post
Invoke-WebRequest http://localhost:5000/health/ready
Invoke-RestMethod http://localhost:5000/admin/degradation/false -Method Post
```

При деградации `ready` возвращает HTTP 503.

### Метрики

```powershell
Invoke-WebRequest http://localhost:5000/metrics | Select-Object -ExpandProperty Content
```

В метриках есть:

| Метрика | Назначение |
| --- | --- |
| `booking_successful_transitions_total` | успешные переходы |
| `booking_error_transitions_total` | ошибки переходов |
| `booking_duplicate_deliveries_total` | повторные доставки |
| `booking_compensations_total` | выполненные компенсации |
| `booking_step_latency_ms` | грубая задержка по шагам |

## Что показать преподавателю

1. Запустить службу командой `$env:ASPNETCORE_URLS="http://localhost:5000"; dotnet run`.
2. Выполнить успешный сценарий из четырёх событий и показать, что состояние стало `Confirmed`.
3. Повторить событие с тем же `idempotencyKey` и показать `duplicate: true`, неизменное состояние и запись `duplicate_delivery` в консольном журнале.
4. Выполнить сценарий со сбоем `NotifyOwner` и показать состояние `Compensated`, `reservedRoom: false`, запись компенсации в истории и журнале.
5. Открыть `/health/live` и `/health/ready`, затем включить `/admin/degradation/true` и показать, что `/health/ready` возвращает 503.
6. Открыть `/metrics` и показать счётчики успешных/ошибочных переходов, повторов, компенсаций и задержки по шагам.

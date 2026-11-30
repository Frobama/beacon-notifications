# beacon-notifications

Servicio de **notificaciones y escalamiento** de Beacon. Resuelve la guardia, enruta incidentes a equipos, envía avisos y conserva el progreso del escalamiento en MongoDB.

| | |
|---|---|
| Lenguaje | C# / .NET 8 Worker Service |
| Base de datos | MongoDB |
| Mensajería | NATS Core (queue group `notifications`) |
| Escucha | `incident.opened`, `incident.acknowledged`, `incident.resolved` |
| Publica | `notification.sent`, `escalation.triggered` |
| Request/reply | `notifications.oncall.get`, `notifications.policies.list`, `notifications.schedules.list`, `notifications.teams.list`, `notifications.schedule.create` |

## Requisitos

- .NET 8 SDK
- `buf` CLI
- Docker para levantar MongoDB/NATS o conectarse a instancias existentes

El servicio no requiere canales reales en desarrollo: `Channel__Type=log` escribe los avisos en el log. El código de contratos se genera desde `beacon-contracts` `v0.2.0`.

## Configuración

La configuración base está en `src/Beacon.Notifications/appsettings.json`. Las variables de entorno usan la convención doble guion bajo de .NET:

| Variable | Predeterminado | Descripción |
|---|---|---|
| `Nats__Url` | `nats://localhost:4222` | URL del servidor NATS |
| `Mongo__ConnectionString` | `mongodb://beacon:beacon@localhost:27017/notifications?authSource=admin` | Conexión a MongoDB |
| `Mongo__Database` | `notifications` | Base de datos del servicio |
| `Channel__Type` | `log` | `log`, `discord` o `slack` |
| `Channel__WebhookUrl` | vacío | Webhook obligatorio para Discord/Slack |
| `Escalation__PollIntervalSeconds` | `5` | Frecuencia del worker de escalamientos |
| `HostOptions__ShutdownTimeoutSeconds` | `30` | Tiempo máximo para apagar los workers |
| `HostOptions__WorkerDrainTimeoutSeconds` | `20` | Tiempo máximo para terminar mensajes en curso durante el apagado |
| `Http__Url` | `http://0.0.0.0:8080` | Dirección HTTP de salud |

Discord y Slack envían el mensaje a un webhook HTTP; Discord usa la propiedad `content` y Slack `text`. Al usar un webhook real, configura la URL por entorno y no la guardes en el repositorio. La aplicación falla al arrancar si el tipo del canal no es válido o falta el webhook.

## Datos de demostración

Si la colección de equipos está vacía, al arrancar se crean:

- Equipo `platform`, con servicio `"*"` para atender servicios sin coincidencia exacta.
- Usuarios `ana`, `bruno` y `carla`.
- Política de tres niveles, con espera de un minuto por nivel.
- Turno de `ana` desde el arranque por los siguientes 30 días.

El nivel 1 siempre proviene del calendario. Los niveles siguientes usan los usuarios indicados en la política. Un id de usuario sin perfil se muestra como su nombre.

## Ejecutar localmente

Levanta MongoDB y NATS (por ejemplo, con [`beacon-infra`](https://github.com/Frobama/beacon-infra)), y luego:

```powershell
buf generate "https://github.com/Frobama/beacon-contracts.git#tag=v0.2.0" --template buf.gen.yaml
dotnet restore Beacon.Notifications.sln
dotnet test Beacon.Notifications.sln -c Release /p:CollectCoverage=true /p:CoverletOutputFormat=cobertura /p:CoverletOutput=TestResults/coverage.cobertura.xml /p:Threshold=60 /p:ThresholdType=line /p:ThresholdStat=total /p:ExcludeByFile="**/gen/**/*.cs"
dotnet run --project src/Beacon.Notifications/Beacon.Notifications.csproj
```

También están disponibles `make test`, `make build`, `make run` y `make docker` en entornos con GNU Make. `make proto` genera el código C# en `gen/csharp` usando el plugin `buf.build/protocolbuffers/csharp:v28.3`, alineado con `Google.Protobuf 3.28.3`. Los archivos generados no se versionan.

El servicio usa los puertos de infraestructura `4222` (NATS) y `27017` (MongoDB); no expone HTTP ni gRPC en esta fase.
El puerto HTTP `8080` ofrece `GET /livez` (proceso vivo) y `GET /readyz` (MongoDB y NATS disponibles). `readyz` responde `503` si alguna dependencia no está disponible. En Kubernetes, guarda `Channel__WebhookUrl` en un Secret y expón ese Secret como variable de entorno; no incluyas una URL real en ConfigMaps ni en el repositorio.

## Canales

Para desarrollo:

```powershell
$env:Channel__Type = "log"
```

Para usar Discord o Slack, configura ambas variables en el entorno donde corre el proceso:

```powershell
$env:Channel__Type = "discord" # o "slack"
$env:Channel__WebhookUrl = "<URL del webhook>"
```

El estado pendiente se guarda en MongoDB y se actualiza con una operación atómica, por lo que reinicios y varias réplicas conservan el progreso y solo una réplica puede avanzar un mismo nivel. NATS Core no persiste eventos: un `incident.opened` emitido mientras el consumidor está caído puede perderse; activar JetStream o reconciliar incidentes abiertos queda para una fase posterior.

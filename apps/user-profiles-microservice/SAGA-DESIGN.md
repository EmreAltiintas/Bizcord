# Saga: en bruger bliver bannet

Task 02, Implement the Saga pattern. Sagaen er implementeret med Rebus (`Saga<BanSagaData>`) over RabbitMQ.

## 1. Scenarie

En moderator bander en bruger. Tre services er med:

| Service | Status | Opgave |
|---|---|---|
| User Service | Rigtig | Markerer brugeren som bandlyst og styrer sagaen |
| Channel | Stub (`SagaStubs.Worker`) | Fjerner brugeren fra alle kanaler |
| Streaming | Stub (`SagaStubs.Worker`) | Afslutter brugerens opkald |

Det er en saga, fordi de tre services er separate processer, som kun taler sammen med beskeder over RabbitMQ. Der er ingen fælles transaktion. Systembeskeder i kanalerne og sessions er uden for scope (se afsnit 8).

## 2. Diagrammer

"Orkestrator" er Rebus-sagaen `BanSaga` i User Service. Kommandoer til Channel og Streaming sendes med `Send` til køerne `channel-stub` og `streaming-stub`. Stubbene svarer med `Reply`. Hændelser som `UserBannedEvent` udsendes med `Publish`. Retry med backoff sker med `Defer` (Rebus deferred messages). Timeout pr. trin sker med `DeferLocal`, som sender en `StepTimeout` tilbage til sagaen selv.

**Happy path**

```mermaid
sequenceDiagram
    participant M as Moderator
    participant O as Orkestrator
    participant C as Channel
    participant S as Streaming

    M->>O: BanUserCommand
    Note over O: Trin 1: brugeren bandlyses
    O->>C: RemoveUserFromChannelsCommand
    C-->>O: UserRemovedFromChannelsEvent
    O->>S: TerminateUserStreamsCommand
    S-->>O: UserStreamsTerminatedEvent
    Note over O: Sagaen er færdig
```

**Fejl i trin 1** (brugeren findes ikke, eller er allerede bandlyst)

```mermaid
sequenceDiagram
    participant M as Moderator
    participant O as Orkestrator

    M->>O: BanUserCommand
    O-->>M: UserBanFailedEvent
    Note over O: Sagaen stopper. Intet er ændret
```

**Fejl i trin 2** (trin 3 er det samme med Streaming)

```mermaid
sequenceDiagram
    participant O as Orkestrator
    participant C as Channel

    loop op til 3 forsøg, med ventetid mellem
        O->>C: RemoveUserFromChannelsCommand
        Note over O: DeferLocal StepTimeout
        alt fejlsvar
            C-->>O: ChannelRemovalFailedEvent
        else intet svar i tide
            O-->>O: StepTimeout
        end
    end
    Note over O: Giver op: NeedsOperator = true
    Note over O: Banen står, og sagaen går videre til trin 3
```

**Unban**

```mermaid
sequenceDiagram
    participant M as Moderator
    participant O as Orkestrator
    participant C as Channel

    M->>O: UnbanUserCommand
    Note over O: Afvises (409), hvis ban-sagaen stadig kører
    O-->>M: UserUnbannedEvent
    O->>C: RestoreChannelMembershipCommand
    alt det lykkes
        C-->>O: ChannelMembershipRestoredEvent
    else det fejler
        C-->>O: ChannelMembershipRestoreFailedEvent
        Note over O: NeedsOperator = true
    end
```

## 3. Trin og beskeder

| Trin | Startes af | Succes | Fejl | Kompensation | Kan reverseres? |
|---|---|---|---|---|---|
| 1. Bandlys (User Service) | `BanUserCommand` | `UserBannedEvent` | `UserBanFailedEvent` | Unban | Ja, men kun efter moderatorens beslutning |
| 2. Fjern fra kanaler (Channel) | `RemoveUserFromChannelsCommand` | `UserRemovedFromChannelsEvent` | `ChannelRemovalFailedEvent` | `RestoreChannelMembershipCommand` efter unban | Delvist. Medlemskab kan gendannes, men systembeskeden kan ikke slettes |
| 3. Afslut opkald (Streaming) | `TerminateUserStreamsCommand` | `UserStreamsTerminatedEvent` | `StreamTerminationFailedEvent` | Ingen | Nej. Opkaldet er væk |
| Unban (User Service) | `UnbanUserCommand` | `UserUnbannedEvent` | Ingen | Ny ban | Ja |
| Gendan medlemskab (Channel) | `RestoreChannelMembershipCommand` | `ChannelMembershipRestoredEvent` | `ChannelMembershipRestoreFailedEvent` | Ingen | Ja |

Alle beskeder ligger i `UserService.Messages.Bans` og har `SagaId` og `UserId`. Fejl-events har også `Reason`. Kommandoerne til Channel og Streaming har også `Attempt` (forsøg nr.), som fejl-eventet sender tilbage. `BanUserCommand` og `UnbanUserCommand` har `ModeratorId`. `StepTimeout` er en intern besked fra sagaen til sig selv med `SagaId`, `Step` og `Attempt`.

## 4. Saga-state

`BanSagaState` har et flag for hvert trin: `UserBanned`, `ChannelsRemoved`, `StreamsTerminated`, og `ChannelsGaveUp` og `StreamsGaveUp` hvis et trin gav op. Hertil kommer `ChannelAttempts`, `StreamAttempts`, `MembershipRestored`, `MembershipRestoreFailed`, `IsCompleted`, `IsFailed`, `NeedsOperator`, `StartedAt` og `CompletedAt`. Den ligger bag `ISagaStateRepository` med `GetById`, `GetLatestByUserId` og `Save`.

Beskeder kan komme flere gange (at-least-once). Derfor gælder:

- En besked for et trin, der allerede er registreret i state, ignoreres.
- Et fejl-event eller en timeout med et forkert `Attempt` ignoreres, så en dublet eller et sent svar ikke bruger et forsøg.
- `Ban` og `Unban` på brugeren kan køres flere gange uden ekstra effekt.

## 5. Fejl og "hard question"

Banen rulles ikke tilbage, hvis trin 2 eller 3 fejler, fordi den er en sikkerhedsbeslutning. Trin 2 og 3 prøves igen op til 3 gange (1 og 2 sekunders ventetid). Hvis de stadig fejler, sættes `NeedsOperator`, og en operatør tager over.

**Hvis banen lykkes, men opkaldet ikke kan afsluttes:** Brugeren er bandlyst. Sagaen afsluttes med `NeedsOperator`, ikke som fejlet, for banen lykkedes. Opkaldet kan køre, til en operatør afslutter det. Tilstanden kan ses med `GET api/user-profiles/sagas/{sagaId}`.

**Hvis et svar aldrig kommer:** Hver gang sagaen sender en kommando til Channel eller Streaming, planlægger den en `StepTimeout` til sig selv med samme `Attempt`. Standard er 5 sekunder (`BanSaga:StepTimeout`). Ved et nyt forsøg er ventetiden backoff plus timeout, så uret først starter, når kommandoen sendes. Er trinnet ikke afgjort, når timeouten kommer, tælles forsøget som fejlet og går gennem samme retry og giv-op som et fejl-event. Timeouten ignoreres, hvis sagaen er slut, trinnet er afgjort, eller `Attempt` er gammel. Worst case pr. trin er 3 gange timeout plus 3 sekunders backoff (18 sekunder med standarden). Derefter giver trinnet op, så sagaen altid slutter, og unban ikke blokeres for evigt. Der er stadig ingen liste over sagaer, der kræver en operatør.

## 6. Valg: orkestrering

**(a) Hvorfor orkestrering.** Rækkefølgen betyder noget: først bandlyses brugeren, så fjernes brugeren fra kanaler, så afsluttes opkald. Retry-reglerne og beslutningen "operatør skal handle" er samlet ét sted, så man kan se, om sagaen er færdig. De andre services svarer kun på en kommando.

Kompensation sker bevidst kun ved unban, fordi banen er en sikkerhedsbeslutning. Det adskiller sig fra Moodle-eksemplets baglæns kompensation. Her prøver vi igen frem for at rulle tilbage.

**(b) Hvad der var sværere med koreografi.** Rækkefølgen og retry-reglerne ville ligge spredt i tre services, som forskellige hold ejer. Ingen enkelt service ved, om hele sagaen er færdig. Og et nyt trin kræver, at man ændrer en anden services kode. Prisen ved orkestrering er, at User Service kender de andre services kommandoer.

**(c) Hvor state ligger.** I User Service, fordi sagaen kører der og skal vide, hvilke trin der allerede er gjort. Rebus gemmer `BanSagaData` i hukommelsen (`StoreInMemory`), og det samme gælder udskudte beskeder (retry). Vi har ingen database, så begge dele går tabt ved genstart. `InMemorySagaStateRepository` er en læsemodel, som `GET sagas/{sagaId}` og unban-kontrollen bruger. Sagaen skriver en kopi dertil efter hvert trin.

**Ugens fokuspunkter**

- **Konsistens:** Der er ingen fælles transaktion. Systemet bliver konsistent til sidst, og undervejs er brugeren kun delvist bandlyst.
- **Kobling:** Services deler kun kontraktprojektet `UserService.Messages`. Rebus finder beskedtypen ud fra typenavnet i beskeden, så modtageren skal have samme klasse i samme namespace og assembly. Flyttes kontrakterne, kan modtagerne ikke læse beskederne. Afsenderen kender modtagerens kønavn (`SagaQueues`), men ikke dens kode.
- **Kan det reverseres?** Se kolonnen i afsnit 3.
- **Hvordan fejler det?** Se afsnit 2 og 5.

## 7. Kørsel og demo

| Endpoint (rolle `internal-service`) | Svar |
|---|---|
| `POST /api/user-profiles/{id}/ban` med `{ "reason": "..." }` | 202 med `sagaId` |
| `POST /api/user-profiles/{id}/unban` | 202, eller 409 mens ban-sagaen kører |
| `GET /api/user-profiles/sagas/{sagaId}` | Saga-state, eller 404 |

Stubbene fejler de første N forsøg pr. saga. Det sættes i `docker-compose.yaml` med `CHANNEL_FAIL_FIRST_ATTEMPTS` og `STREAMING_FAIL_FIRST_ATTEMPTS` (0 fejler aldrig, 99 fejler altid):

```bash
CHANNEL_FAIL_FIRST_ATTEMPTS=2 STREAMING_FAIL_FIRST_ATTEMPTS=0 docker compose up -d --force-recreate channel-stub streaming-stub
```

| Channel fejler | Streaming fejler | Resultat |
|---|---|---|
| 0 | 0 | Alt lykkes, `needsOperator` er false |
| 2 | 0 | Kanaler fjernes ved tredje forsøg (`channelAttempts` 3), `needsOperator` er false |
| 0 | 99 | Streaming giver op (`streamsGaveUp`), men `userBanned` er true og `needsOperator` er true |

## 8. Kendte begrænsninger

- State ligger i hukommelsen. Den forsvinder ved genstart og virker kun med én instans.
- Der er ingen outbox. Går servicen ned mellem at gemme state og sende en besked, kan de to være uens (samme hul som FP-02 i `FAILURE_POINTS.md`).
- Ventetid før et nyt forsøg og timeouts er udskudte beskeder i hukommelsen. De går tabt ved genstart.
- JWT'er har ingen state. Et token, der er udstedt før banen, virker til det udløber, så sessions kan ikke afbrydes herfra. Andre services skal selv tjekke, om brugeren er bandlyst.
- `IsBanned` tjekkes ikke af nogen endpoint endnu.
- Der postes ingen systembesked i kanalerne. Det er Channel-servicens opgave.
- Gendannelse af medlemskab prøves ikke igen. Fejler den, sættes `NeedsOperator`.

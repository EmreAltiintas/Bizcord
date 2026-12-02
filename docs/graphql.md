# GraphQL presentation layer (week 47)

Task: T02 GraphQL presentation layer.

## Design decisions

| Decision | Why | Alternatives considered |
|---|---|---|
| GraphQL is a presentation layer in `UserService.Api`, next to the REST controllers | Both call the same application service `IUserProfileService`. No business logic is in the GraphQL types, so the layers are decoupled | A separate GraphQL service: more moving parts for one service |
| HotChocolate 16 with `MapGraphQL()` at `/graphql` | .NET library with ASP.NET Core authorization integration | GraphQL.NET, Strawberry Shake (client side) |
| Same authorization policies as REST (`AuthorizationPolicies`) on every field | One security model, so GraphQL cannot be used to bypass REST rules | A separate model |
| Queries need role `internal-service`. Mutations need scope `user-profiles.write` | Matches REST: reading other users is internal only | Public reads |
| The profile id comes from the token `sub`, as in REST. `updateUserProfile` rejects an id that differs from `sub` | A user can only change their own profile | Id from input |
| Errors use `GraphQLException` with a code: `NOT_FOUND`, `CONFLICT`, `BAD_REQUEST`, `FORBIDDEN` | Clients get a code and not a stack trace | HTTP status codes only |
| Routed through the gateway at `/graphql` | One entry point | Publishing the service port |

Code: `apps/user-profiles-microservice/src/UserService.Api/GraphQL/` (`UserProfileQueries.cs`, `UserProfileMutations.cs`, inputs, `GraphQLServiceCollectionExtensions.cs`).

Schema:

```graphql
type Query {
  userProfile(id: UUID!): UserProfileContract
  userProfiles: [UserProfileContract!]!
}
type Mutation {
  createUserProfile(input: CreateUserProfileInput!): UserProfileContract!
  updateUserProfile(id: UUID!, input: UpdateUserProfileInput!): UserProfileContract!
}
```

## Limits

- No subscriptions, no paging, no filtering, no DataLoader. The store is in memory.
- Only the profile endpoints are exposed. Ban, unban and saga status are REST only.
- The gateway only checks that the token is valid for `/graphql`. The service applies the role and scope rules per field.

## How to run

Part of the stack, see [README.md](README.md#run). Endpoint through the gateway: `POST http://localhost:8080/graphql`.

## How to verify

Prepare tokens ([helper](README.md#helper-used-in-the-verify-steps)):

```bash
U=bbbbbbbb-0000-0000-0000-000000000001
TU=$(tok "{\"sub\":\"$U\",\"scope\":\"user-profiles.write\"}")
TM=$(tok '{"sub":"33333333-3333-3333-3333-333333333333","role":"internal-service"}')
gql() { curl -s -X POST localhost:8080/graphql -H "Authorization: Bearer $1" -H "Content-Type: application/json" -d "$2"; echo; }
```

| Step | Command | Expected |
|---|---|---|
| Create a profile (mutation) | `gql $TU '{"query":"mutation { createUserProfile(input:{displayName:\"Gql User\"}) { id displayName } }"}'` | `{"data":{"createUserProfile":{"id":"bbbbbbbb-...","displayName":"Gql User"}}}` |
| Same mutation again | the command above | `"errors":[{"message":"A profile for this user already exists.",..."code":"CONFLICT"}]` |
| List profiles (query) | `gql $TM '{"query":"{ userProfiles { id displayName presenceStatus } }"}'` | `{"data":{"userProfiles":[{"id":"bbbbbbbb-...","displayName":"Gql User",...}]}}` |
| Get one profile | `gql $TM "{\"query\":\"{ userProfile(id:\\\"$U\\\") { id displayName } }\"}"` | the profile |
| Update own profile | `gql $TU "{\"query\":\"mutation { updateUserProfile(id:\\\"$U\\\", input:{displayName:\\\"Renamed\\\", avatarUrl:null, presenceStatus:\\\"Online\\\"}) { displayName presenceStatus } }\"}"` | `{"data":{"updateUserProfile":{"displayName":"Renamed","presenceStatus":"Online"}}}` |
| Query with a user token (no role) | `gql $TU '{"query":"{ userProfiles { id } }"}'` | An authorization error (`AUTH_NOT_AUTHORIZED`), no data |
| No token | `curl -s -o /dev/null -w "%{http_code}\n" -X POST localhost:8080/graphql -H "Content-Type: application/json" -d '{"query":"{ userProfiles { id } }"}'` | `401` from the gateway |

`presenceStatus` after creation is `Offline`. The update example sets `Online`.

# GraphQL presentation layer (week 47)

Task 02: add a GraphQL presentation layer.

## Design decisions

| Decision | Why | Alternatives |
|---|---|---|
| GraphQL is a presentation layer in `UserService.Api`, next to the REST controllers | Both call `IUserProfileService`. The GraphQL types hold no business logic | A separate GraphQL service |
| HotChocolate 16, endpoint `/graphql` | .NET library with ASP.NET Core authorization | GraphQL.NET |
| Same authorization policies as REST on every field | GraphQL cannot be used to bypass REST rules | A separate model |
| Queries need role `internal-service`. Mutations need scope `user-profiles.write` | Same as REST: reading other users is internal only | Public reads |
| The profile id comes from the token `sub`. `updateUserProfile` rejects another id | A user can only change their own profile | Id from the input |
| Errors are `GraphQLException` with a code: `NOT_FOUND`, `CONFLICT`, `BAD_REQUEST`, `FORBIDDEN` | Clients get a code, not a stack trace | HTTP status only |
| Routed through the gateway at `/graphql` | One entry point | Publishing the service port |

Code: `apps/user-profiles-microservice/src/UserService.Api/GraphQL/`.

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

- No subscriptions, paging, filtering or DataLoader.
- Only profiles are exposed. Ban, unban and saga status are REST only.
- The gateway only checks that the token is valid. The service checks role and scope per field.

## Run

GraphQL is part of the stack, see [README.md](README.md#run). Endpoint: `POST http://localhost:8080/graphql`.

## Verify

Define `tok` from the [README](README.md#token-helper), then:

```bash
U=bbbbbbbb-0000-0000-0000-000000000001
TU=$(tok "{\"sub\":\"$U\",\"scope\":\"user-profiles.write\"}")
TM=$(tok '{"sub":"33333333-3333-3333-3333-333333333333","role":"internal-service"}')
gql() { curl -s -X POST localhost:8080/graphql -H "Authorization: Bearer $1" -H "Content-Type: application/json" -d "$2"; echo; }
```

| Step | Command | Expected |
|---|---|---|
| Create a profile | `gql $TU '{"query":"mutation { createUserProfile(input:{displayName:\"Gql User\"}) { id displayName } }"}'` | `{"data":{"createUserProfile":{"id":"bbbbbbbb-...","displayName":"Gql User"}}}` |
| Create again | same command | an error with code `CONFLICT` |
| List profiles | `gql $TM '{"query":"{ userProfiles { id displayName presenceStatus } }"}'` | `{"data":{"userProfiles":[{"id":"bbbbbbbb-...",...}]}}` |
| Get one profile | `gql $TM "{\"query\":\"{ userProfile(id:\\\"$U\\\") { id displayName } }\"}"` | the profile |
| Update own profile | `gql $TU "{\"query\":\"mutation { updateUserProfile(id:\\\"$U\\\", input:{displayName:\\\"Renamed\\\", avatarUrl:null, presenceStatus:\\\"Online\\\"}) { displayName presenceStatus } }\"}"` | `{"data":{"updateUserProfile":{"displayName":"Renamed","presenceStatus":"Online"}}}` |
| Query with a user token | `gql $TU '{"query":"{ userProfiles { id } }"}'` | error `AUTH_NOT_AUTHORIZED`, no data |
| No token | `curl -s -o /dev/null -w "%{http_code}\n" -X POST localhost:8080/graphql -H "Content-Type: application/json" -d '{"query":"{ userProfiles { id } }"}'` | `401` from the gateway |

# Kits

A kit teaches Guardkeep one application: what to measure, what the LLM may look at, and what may be changed. It is a JSON file, so a new
application needs no change in Guardkeep.

A kit names fixed programs with fixed arguments. The LLM picks one and fills in checked values, and no shell reads them. So the actions of a
kit are part of the harness, and work without `anyCommand`.

`sudo guardkeep kits` lists the kits, says what is wrong with your own, and proposes those for applications that run here without one. Guardkeep brings
kits for `postgres`, `mysql`, `mariadb`, `redis` (also for Valkey) and `pm2`.

## Use a kit

```json
"kits": [
  { "kit": "postgres", "name": "shop-db", "in": "docker:shop-postgres-1", "options": { "user": "shop" }, "limits": { "connections": 70 } }
]
```

| Setting | Meaning |
|---|---|
| `kit`, `name` | which kit, and your name for this place. The same kit can be used many times. |
| `in` | the container it runs in. Without it, the programs run on the server itself. |
| `runAs` | the account for the programs, instead of the one in the kit |
| `options`, `limits` | values for the options of the kit, and other limits for its monitors |
| `environment` | environment variables for the programs, such as a password, see [below](#passwords) |
| `off` | names of monitors, checks and actions that you do not want here |

The setup adds the kits that fit the containers and services it finds. After a change, run `sudo guardkeep check`: it runs every monitor once.

## PM2

PM2 runs for one account, so the kit needs to know which. The setup and `sudo guardkeep kits` find it when the service exists that `pm2 startup` makes,
and take the place of Node.js from there:

```json
{ "kit": "pm2", "name": "pm2-deploy", "runAs": "deploy", "environment": { "PATH": "/home/deploy/.nvm/versions/node/v24.0.0/bin:/usr/bin:/bin" } }
```

After an update of Node.js with nvm, change the path here too. For PM2 in a container, set `in` instead of `runAs`. An app that you stopped is no
problem. One that was given up, or starts again and again for four minutes, is. The environment variables of the apps are never shown.

## Passwords

In a container, the kits for MySQL, MariaDB and Redis use the password with which the container was started (`MYSQL_ROOT_PASSWORD`,
`MARIADB_ROOT_PASSWORD`, `REDIS_PASSWORD`). PostgreSQL needs none there. On the server itself, MySQL and MariaDB normally let root in without one.

If the password is somewhere else, name it in the settings, which only root and Guardkeep can read:

```json
{ "kit": "redis", "name": "cache", "in": "docker:cache", "environment": { "REDISCLI_AUTH": "the password" } }
```

For MySQL and MariaDB the variable is `MYSQL_PWD`, for PostgreSQL `PGPASSWORD`. The password reaches only the program, and does not show in the list
of processes. In a container, the kit for PostgreSQL takes the user from
`POSTGRES_USER` when the settings do not name one. An account with fewer rights is better than root: `"options": { "user": "monitor" }`. In MySQL it needs `PROCESS`, and
`CONNECTION_ADMIN` to end queries.

## Write a kit

Put a file into `/etc/guardkeep/kits`, or `C:\ProgramData\guardkeep\kits` on Windows, and run `sudo guardkeep kits`. Comments are allowed.

```json
{
  "name": "queue",
  "title": "Job queue",
  "options": [{ "name": "tenant", "default": "main", "allowed": "[a-z]+" }],
  "monitors": [
    { "name": "waiting", "title": "Waiting jobs", "above": 100, "minutes": 5, "run": ["/usr/local/bin/queue", "count", "{tenant}"] },
    { "name": "health", "title": "Queue", "exitCode": true, "everyMinutes": 5, "run": ["/usr/lib/nagios/plugins/check_queue"] }
  ],
  "checks": [
    { "name": "jobs", "description": "the waiting jobs: id, age and kind", "run": ["/usr/local/bin/queue", "list", "{tenant}"] }
  ],
  "actions": [
    {
      "name": "drop_job", "description": "Deletes one waiting job", "risk": "high",
      "parameters": [{ "name": "id", "description": "The id of the job", "allowed": "[0-9]{1,9}", "seenIn": "jobs" }],
      "run": ["/usr/local/bin/queue", "drop", "{id}"],
      "verify": "waiting"
    }
  ]
}
```

- **A monitor** opens an incident. Either the first number of its output is compared with `above` or `below`, or its exit code counts, as with
  the plugins of Nagios: 0 is fine, 1 a warning, 2 a problem. `minutes` is how long it must last.
- **A check** is for the LLM, and must only read. Guardkeep cannot know whether it does.
- **An action** with the risk `high`, which is the default, always asks you. Only `low` can be set to `auto` in `harness.modes`, under its
  full name, here `queue_drop_job`.
- **`allowed`** is a regular expression that the whole value must match. Keep it as narrow as you can.
- **`seenIn`** names a check. Right before the action, Guardkeep runs it, and the value must be the first word of one of its lines.
- **`verify`** names a monitor or check that shows afterwards whether it helped. **`undo`** names the action that takes it back.
  **`expect`** is a regular expression for the output of programs that report a failure only there.
- **`environment`** names variables that the programs need, such as `{ "name": "MYSQL_PWD", "from": ["MYSQL_ROOT_PASSWORD"] }`: the first variable
  in `from` that the container has gives the value.
- **`find`** lists names of images and services by which the setup recognizes the application. `{runAs}` in the name of a service stands for the
  account, as in `pm2-{runAs}`.

Programs on the server run as root unless you set `runAs`. **Whoever writes a kit therefore has full rights**, so only root can write to the
folder, and Guardkeep ignores files that others can change. Install only kits that you trust. Do not put passwords into a kit: as
arguments they would show in the list of processes. Use `environment`.

## Restore test of a database

With `restore`, a kit says how to try whether a dump can be used ([README](../README.md#test-whether-a-backup-can-be-restored)). It runs in a container of its own that is deleted
afterwards and has no network, so `load` and `count` are lines for a shell:

| Field | What it does |
|---|---|
| `environment`, `arguments` | for the container, so that its database lets `root` in without a password |
| `ready` | a program that ends with 0 as soon as the database answers |
| `load` | loads the dump. It is `/guardkeep/dump`, and `{unpack}` stands for the program that writes it out unpacked, such as `gzip -dc` |
| `count` | writes the number of rows of each table, one in a line |

`load` ends with 0 when all went well, 20 for a damaged file, 21 for a dump without its end, and 22 when the database refused something. In that case, it may write the line and the code
of the first error, such as `120 42P01`. All other output is thrown away. The kits in `src/Guardkeep.Core/Kits` are examples.

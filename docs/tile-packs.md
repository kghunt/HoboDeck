# Making a tile pack

A tile pack adds tiles to HoboDeck that show something from a website, or send something to one, and [lists](#lists) that fill a whole page. It is a single file,
`hobodeck-pack.json`, with no code in it.

To share one, put the file in a public GitHub repository, at the top or in a folder, and give people the link, such as
`https://github.com/you/your-pack` or `https://github.com/you/packs/tree/main/weather`. They paste it into
**Connections > Tile packs setup...**.

To try yours first, paste the file's full path into the same box instead, such as `C:\packs\mine\hobodeck-pack.json`.
After changing it, use **Check for update**. HoboDeck says what is wrong if it cannot read the file.

There are [several to copy from](../packs/README.md), such as [GitHub](../packs/github/hobodeck-pack.json).

## An example

```json
{
  "name": "My lamp",
  "about": "Turns my lamp on and off.",
  "sites": ["api.example.com"],
  "settings": [
    { "id": "key", "name": "API key", "kind": "secret", "hint": "From your account page" }
  ],
  "tiles": [
    {
      "id": "lamp",
      "name": "Lamp",
      "icon": "g:EA80",
      "show": {
        "url": "https://api.example.com/lamp",
        "headers": { "Authorization": "Bearer {{key}}" },
        "every": 30,
        "detail": "[[brightness]]%",
        "lit": { "value": "state", "is": "on" }
      },
      "tap": {
        "url": "https://api.example.com/lamp/toggle",
        "method": "POST",
        "headers": { "Authorization": "Bearer {{key}}" },
        "body": { "from": "HoboDeck" },
        "done": "Switched"
      }
    }
  ]
}
```

## The pack

| | |
|---|---|
| `name` | What it is called. Needed. |
| `about` | One sentence on what it does. |
| `sites` | Every website it uses, up to 10, as plain names such as `api.example.com`. People see these before they add the pack. |
| `settings` | What to ask the user for once, up to 10. |
| `tiles` | The tiles, up to 40. |
| `lists` | [Lists that fill a page](#lists), up to 10. |
| `login` | [How to log in](#logging-in), if it needs that. |

It needs `tiles`, `lists` or both.

## A setting

| | |
|---|---|
| `id` | Small letters, numbers and `_`. Use the value anywhere in a request as `{{id}}`. |
| `name` | What the user sees, up to 24 characters. |
| `kind` | `secret` for keys and passwords, which can be sent but never shown. `address` for something on the user's own network, such as `http://192.168.1.20`. Leave out for anything else. |
| `hint` | Where to find it. |
| `optional` | `true` if it can be left blank. |

## A tile

| | |
|---|---|
| `id` | Small letters, numbers, `-` and `_`. Do not change it later, or tiles already on a deck stop working. |
| `name` | What it is called in the list. |
| `label` | The words on the tile, unless the user types their own. |
| `icon` | `g:` and the code of a [Segoe MDL2 Assets](https://learn.microsoft.com/windows/apps/design/style/segoe-ui-symbol-font) symbol. |
| `asks` | Something to ask for on each tile, such as `the server's address`. Use it as `{{text}}`. |
| `show` | A request to make every so often, and how to show the answer. |
| `tap` | A request to make when the tile is tapped. |

A tile needs `show`, `tap` or both.

## Requests

Both `show` and `tap` have:

| | |
|---|---|
| `url` | Begins with `https://` and one of the pack's `sites`, or with an `address` setting: `{{bridge}}/status`. |
| `method` | `GET` or `POST` for `show`; also `PUT`, `PATCH` or `DELETE` for `tap`. Left out, it is `GET` for `show` and `POST` for `tap`. |
| `headers` | Such as `{ "Authorization": "Bearer {{key}}" }`. |
| `body` | Text, or JSON written as it is. Not with `GET`. |

`tap` can also have `done`, the note shown for a moment, up to 22 characters.

`show` can also have:

| | |
|---|---|
| `every` | Seconds between requests, 10 or more. 60 if left out. |
| `value` | The big text. About 14 characters fit. |
| `detail` | The small text under it. About 22 characters fit. |
| `none` | What `detail` says instead when something `value` needs is not in the answer, such as *Not printing*. |
| `label` | The tile's label, when it comes from the answer. |
| `bar` | Where to find a number from 0 to 100, for a bar. |
| `full` | The number that makes a whole bar, if it is not 100. Such as `1` when half done is 0.5. |
| `lit` | When the tile lights up. Where to find something that is true or not 0, or `{ "value": "state", "is": "on" }`, or `{ "value": "temp", "above": 30 }`, or `below`. |

In `value`, `detail` and `label`, `[[...]]` stands for part of the answer: `[[current.temp]]`, or `[[items[0].name]]` for the
first in a list. `[[.]]` is the first line of an answer that is not JSON. For numbers, `[[price|0.00]]` shows two decimal
places, `[[count|0]]` none, and `[[count|k]]` shortens large ones, such as 12.3k.
For a number of seconds, `[[left|duration]]` shows how long that is, such as 1h 20m, and `[[left|ends]]` the time it will be then, such as 18:45 or Tue 02:10.
`[[state|words]]` shows `IN_USE` as *In use*. These three and `none` need HoboDeck 1.38 or later.
`[[done|percent]]` shows 0.42 as 42%, and `[[speed|bytes]]` a number of bytes as 640 KB or 1.2 GB.

A `body` sent with the header `"Content-Type": "application/x-www-form-urlencoded"` is written like `name={{user}}&id=5`. What goes in is made safe for it.

`percent`, `bytes`, `full`, `optional`, `lists` and `login` need HoboDeck 1.43 or later. Say so where you share your pack: earlier versions leave them out, or say the pack has no tiles.

## Lists

A list fills the empty squares of a page with whatever there is at the time, such as downloads or jobs, a tile for each. The user chooses it for a page under
**Fill empty squares**. When there are more than fit, the last square turns to the rest. See [qBittorrent](../packs/qbittorrent/hobodeck-pack.json) for a whole one.

```json
"lists": [
  {
    "id": "jobs",
    "name": "Jobs",
    "show": {
      "url": "{{address}}/api/jobs",
      "every": 5,
      "items": "jobs",
      "key": "id",
      "label": "[[name]]",
      "value": "[[done|percent]]",
      "detail": "[[left|duration]] left",
      "bar": "done",
      "full": 1,
      "empty": "No jobs",
      "when": [
        {
          "value": "state",
          "is": ["failed", "cancelled"],
          "show": { "detail": "Failed", "colour": "red", "lit": true },
          "tap": { "url": "{{address}}/api/jobs/[[id]]/retry", "done": "Trying again" }
        }
      ]
    },
    "tap": { "url": "{{address}}/api/jobs/[[id]]/stop", "done": "Stopping" }
  }
]
```

A list has `id`, `name`, `icon`, `show` and `tap` like a tile. `show` is needed, and has everything a tile's has except `none`. In all of it, and in `tap`,
`[[...]]` and the places to find something are in the one item, not the whole answer. It can also have:

| | |
|---|---|
| `items` | Where the list is in the answer. Leave it out if the answer is the list. If the items have names instead of being in a row, that works too. |
| `key` | Where to find what tells one item from another, such as its number. A tap goes by this. Needed. |
| `label` | The item's name. Needed. |
| `every` | Seconds between requests. 10 if left out. It can be as low as 5 for an `address` setting. |
| `colour` | `blue`, `orange`, `green`, `red`, `purple` or `teal`. |
| `empty` | What to say when there are none, up to 22 characters. |
| `when` | What to do differently for some items, up to 20. The first that fits is used. |

Each `when` has a test, written as for `lit`: `value` with `is`, `above` or `below`. `is` can be one thing or several. Then it has `show`, with any of `value`, `detail`,
`colour` and `lit` (`true` or `false`), or a `tap` to use instead, or both.

HoboDeck uses the first 200 items, in the order they come. Only a `tap` can have `[[...]]` in its address or body.

## Logging in

If a header with a key is not enough, `login` is a request that logs in and gets a cookie:

```json
"login": {
  "url": "{{address}}/login",
  "headers": { "Content-Type": "application/x-www-form-urlencoded" },
  "body": "username={{user}}&password={{password}}"
}
```

HoboDeck sends it when something is answered with 401 or 403, then tries again with the cookie. The cookie goes only to the address that gave it, and is forgotten when
HoboDeck closes. After a wrong password it waits 15 minutes, or until the settings are changed, so that nobody is locked out.

## What a pack cannot do

- Run programs, press keys, or read files.
- Connect anywhere that is not in `sites` or typed by the user. Links that lead to another address are not followed.
- Show a `secret` on a tile.
- Change by itself. The user checks for updates, and sees what it connects to again before using the new one.

# Making a tile pack

A tile pack adds tiles to HoboDeck that show something from a website, or send something to one. It is a single file,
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
| `tiles` | The tiles, up to 40. Needed. |

## A setting

| | |
|---|---|
| `id` | Small letters, numbers and `_`. Use the value anywhere in a request as `{{id}}`. |
| `name` | What the user sees, up to 24 characters. |
| `kind` | `secret` for keys and passwords, which can be sent but never shown. `address` for something on the user's own network, such as `http://192.168.1.20`. Leave out for anything else. |
| `hint` | Where to find it. |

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
| `lit` | When the tile lights up. Where to find something that is true or not 0, or `{ "value": "state", "is": "on" }`, or `{ "value": "temp", "above": 30 }`, or `below`. |

In `value`, `detail` and `label`, `[[...]]` stands for part of the answer: `[[current.temp]]`, or `[[items[0].name]]` for the
first in a list. `[[.]]` is the first line of an answer that is not JSON. For numbers, `[[price|0.00]]` shows two decimal
places, `[[count|0]]` none, and `[[count|k]]` shortens large ones, such as 12.3k.
For a number of seconds, `[[left|duration]]` shows how long that is, such as 1h 20m, and `[[left|ends]]` the time it will be then, such as 18:45 or Tue 02:10.
`[[state|words]]` shows `IN_USE` as *In use*. These three and `none` need HoboDeck 1.38 or later.

## What a pack cannot do

- Run programs, press keys, or read files.
- Connect anywhere that is not in `sites` or typed by the user. Links that lead to another address are not followed.
- Show a `secret` on a tile.
- Change by itself. The user checks for updates, and sees what it connects to again before using the new one.

# VERA20K 自建服务器 + 网页客户端

自己在自己的服务器上跑《红色警戒 2：尤里的复仇》联机：一个大厅、一个中继、一个浏览器网关，外加能在浏览器里直接开打的客户端。

VERA20K 引擎是 [YuriPlanet/vera20k](https://github.com/YuriPlanet/vera20k) 的开源项目，但**官方只开放了中继的协议与实现，大厅不在仓库里**。这个项目把那块补齐，并把整套服务用 C# 重写、用 Docker 部署，同时提供一套网页客户端。

## 它包含什么

| 组件 | 语言 | 作用 |
|---|---|---|
| `VeraLobby` | C# / ASP.NET Core | 大厅：会话、房间、聊天、准备、开局、账号、战绩 |
| `Relay` | C# / .NET 8 | UDP 游戏中继：握手验签、逐跳认证、定向与广播转发 |
| `Gateway` | C# / ASP.NET Core | 浏览器网关：WebSocket ↔ UDP，以及 `/v1` 的 HTTP 转发 |
| `web/` | HTML + 原生 JS | 网页客户端：大厅、单人战役、遭遇战、账号战绩、资源包下载 |

```
浏览器 ──HTTPS /v1──> Gateway ──HTTP──> Lobby ──> SQLite
   │
   └──WSS /game/primary──> Gateway ──UDP──> Relay ──UDP──> 玩家
                                              ▲
桌面客户端 ──────────────UDP 直连──────────────┘
```

## 快速开始

```bash
git clone https://github.com/<you>/vera20k-server.git
cd vera20k-server

# 1. 生成大厅与中继共用的签名密钥
openssl rand -hex 32 > relay-ticket-key
sudo mkdir -p /etc/vera20k
sudo cp relay-ticket-key /etc/vera20k/relay-ticket-key
sudo chmod 600 /etc/vera20k/relay-ticket-key

# 2. 配置
cp .env.example .env
# 把密钥填进 .env 的 VERA_TICKET_KEY_HEX，改 VERA_RELAY_ADDRESS 为你的公网地址

# 3. 起服务
docker compose up -d
docker compose ps
```

起来之后：

```bash
curl http://127.0.0.1:8790/health        # {"protocol":4}
curl http://127.0.0.1:8788/health        # {"gateway":"ok",...}
```

## 网页客户端

`web/` 是纯静态文件，但要跑起来需要三样东西：

1. **VERA20K 的 wasm 包**（不随仓库分发，需要自己编译）
2. **游戏资源**（`.mix` 归档，正版游戏自带）
3. **跨域隔离头**（`COOP: same-origin` + `COEP: require-corp`，否则引擎读不了本地文件）

编译 wasm：

```bash
git clone https://github.com/YuriPlanet/vera20k
cd vera20k
rustup target add wasm32-unknown-unknown
python3 tools/wasm/build.py --threads --network
# 产物在 target/wasm-dist/，把 pkg/ 拷到 web/pkg/
```

`--threads` 用多核跑模拟，明显更流畅；`--network` 打开联机。想让客户端连**你自己的**服务器，编译时指定：

```bash
VERA20K_LOBBY_URL=https://lobby.example.com \
WS_PROXY_URL=wss://wss.example.com \
python3 tools/wasm/build.py --threads --network
```

> 网页版的服务器地址是**编译期常量**，wasm 读不到运行时环境变量。桌面客户端则可以用 `VERA20K_LOBBY_URL` 环境变量直接覆盖。

nginx 最小配置：

```nginx
server {
    listen 443 ssl http2;
    server_name vera.example.com;

    root /var/www/vera-web;

    # 引擎的 retail_reader 用 SharedArrayBuffer，这两个头缺一不可
    add_header Cross-Origin-Opener-Policy "same-origin" always;
    add_header Cross-Origin-Embedder-Policy "require-corp" always;
    add_header Cross-Origin-Resource-Policy "same-origin" always;

    # 大厅 API 同源转发，避开跨域隔离对 CORS 的额外要求
    location ^~ /v1/ {
        proxy_pass http://127.0.0.1:8790;
        proxy_set_header Authorization $http_authorization;
    }

    location / {
        try_files $uri $uri/ =404;
    }
}

server {
    listen 443 ssl http2;
    server_name wss.example.com;

    location / {
        proxy_pass http://127.0.0.1:8788;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_read_timeout 120s;
    }
}
```

> nginx 的 `add_header` **不会**继承到声明了自己 `add_header` 的 location，所以每个 location 都要重复那三行。

## 协议

大厅跑 VERA20K 的 lobby protocol v4，客户端不需要改动就能连。几个关键点：

**会话**（`POST /v1/sessions`）

```json
{"nickname": "Alpha", "protocol": 4, "password": "可选"}
```

带 `password` 走账号登录，不带就是访客。返回 `token`，之后所有请求带 `Authorization: Bearer <token>`。

**命令**（`POST /v1/commands`）—— 一个端点，`operation` 分发：

```
create  join  leave  logout  chat  options  choices  ready
start   relay_ready  renew_relay  finish  kick
```

**ticket 签名**——大厅签、中继验，两者必须字节一致：

```
98 字节 v2 ticket
  ver u8=2 │ room[16] │ source u8 │ expires u64le │
  nonce[16] │ player[16] │ generation u64le │ HMAC-SHA256(32)

被签名的部分是前 66 字节，域常量：
  TICKET_DOMAIN = "VERA20k relay ticket v2\0"
  KEY_DOMAIN    = "VERA20k relay packet key v2\0"
  packet_key    = HMAC(KEY_DOMAIN, 整个 98 字节)
```

```
67 字节 VO2C 定序证书
  "VO2C" │ room[16] │ mask u32le │ hz u16le │
  expiry u64le │ flags u8 │ HMAC-SHA256(32)
  域常量 = "VERA20k relay ordering certificate v2\0"
```

`Relay/Protocol/RelayProtocol.cs` 和 `VeraLobby/Services/TicketService.cs` 是这两段的实现，两边域常量必须同步修改。

## 账号与战绩

`VeraLobby` 用 SQLite 存账号，密码走 Argon2id（19 MiB 内存、2 轮、并行度 2）：

```sql
accounts (id, name UNIQUE NOCASE, password_hash, created_at, wins, losses, draws)
matches  (id, account_id, result, map, mode, players, duration_s, ended_at)
```

数据在 Docker volume 里，`docker compose down` 不会丢。对局结束（`finish`）时，每个**已登录**玩家各记一条。

## 安全说明

- **签名密钥不入库、不进仓库**。`/etc/vera20k/relay-ticket-key` 与 `.env` 的 `VERA_TICKET_KEY_HEX` 必须是同一份字节。
- 网关的 WebSocket 只对 `VERA_RELAYS` 列出的地址建立 UDP 隧道，并校验 `Origin`；不在这两项之内的一律 403，避免它变成开放代理。
- 中继对每个会话独立派生 packet key，用序列号拒重放，ticket 有效期上限 300 秒。
- 大厅默认只监听 `127.0.0.1`，由 nginx 暴露到外网。

## 已知限制

- 大厅状态在内存里，重启会清空房间（账号和战绩在 SQLite，不受影响）。
- 没有 Mod 库、地图库、天梯赛制、观战回放。
- `finish` 目前对同房间所有账号记同一个结果；精确到人的胜负需要客户端各自上报。
- 网页版的随机地图走 `generate_map()`，引擎不提供"列出地图"的接口，所以选图只能靠随机生成或手动挑 `.map` 文件。

## 许可证

MIT。游戏引擎（VERA20K）与游戏数据（红警 2 尤里的复仇）各有其归属，本仓库只包含服务器与客户端代码，不包含任何游戏资源。

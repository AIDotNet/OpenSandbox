# 团队内部托管型应用与工作台平台架构设计

本文档面向 **团队内部托管型应用 / 开发工作台平台** 定位，阐述在 `OpenSandbox.Server`（单节点数据面）之上构建控制面时的核心架构设计，涵盖 **多节点调度、通用模板引擎、子域名预览与多租户治理** 四大支柱。

---

## 1. 总体平台拓扑

```mermaid
flowchart TB
    subgraph Edge["统一入口网关 (TLS + 通配符 DNS *.sandbox.corp.internal)"]
        GW["Ingress / Gateway<br/>路由控制面 API、Web 控制台与 *.sandbox 子域名预览流量"]
    end

    subgraph ControlPlane["平台控制面 (Control Plane)"]
        API["Control Plane API<br/>SSO/OIDC 认证 · RBAC · Quota · 审计"]
        Sched["Multi-Node Scheduler<br/>健康度 / 资源水位 / 镜像亲和 / 租户亲和"]
        Tpl["Generic Template Registry<br/>声明式模板版本 / 变量渲染 / 端口与卷规范"]
        RouteReg["Preview Route Registry<br/>(sandboxId -> nodeEndpoint 缓存)"]
        DB[("PostgreSQL<br/>租户/项目/节点/模板/实例/配额/审计")]
        Redis[("Redis<br/>路由缓存 / 分布式锁 / 限流 / 实时状态")]
    end

    subgraph Nodes["沙箱数据面节点池 (OpenSandbox.Server × N)"]
        N1["Node A (Docker / gVisor)<br/>OpenSandbox.Server"]
        N2["Node B (Docker / Kata)<br/>OpenSandbox.Server"]
        N3["Node C (GPU / 大内存节点)<br/>OpenSandbox.Server"]
    end

    GW -->|/api, /| API
    GW -->|"{port}-{sandboxId}.sandbox.*"| RouteReg
    RouteReg -->|YARP / Nginx 动态反代| N1
    RouteReg -->|YARP / Nginx 动态反代| N2
    API --> Sched
    API --> Tpl
    API --> DB
    API --> Redis
    Sched --> N1
    Sched --> N2
    Sched --> N3
```

---

## 2. 多节点调度设计（Multi-Node Scheduling）

### 2.1 节点注册与容量上报
- 每个运行 `OpenSandbox.Server` 的宿主机作为一个 `SandboxNode` 注册到控制面，包含：
  - **静态属性**：`Region`、`Zone`、`Labels`（如 `arch=arm64`、`runtime=gvisor`、`tier=high-mem`、`gpu=l4`）、总 CPU/内存/磁盘、最大容器数、`InternalUrl`、`AuthToken`（加密存储）。
  - **动态遥测**（心跳周期 10–15s）：节点健康状态、已分配 CPU/内存、活跃沙箱数、宿主机实时负载、已缓存的常用镜像列表。
- 节点支持生命周期状态：`Active`、`Cordoned`（禁止新调度，存量照常运行）、`Draining`（迁移/等待存量释放）、`Unhealthy`。

### 2.2 两阶段调度流水线（Filter -> Score）
1. **预选过滤（Filter）**：
   - 节点状态为 `Active` 且最近心跳未超时；
   - 满足模板/租户声明的 `NodeSelector`（如 `runtime=gvisor`、`gpu=true`）；
   - 剩余可分配 CPU / 内存 / 容器槽位满足本次请求的 `ResourceLimits`。
2. **打分优选（Score）**：
   - **镜像亲和（Image Locality）**：优先调度到已缓存目标镜像的节点，缩短冷启动；
   - **均衡/紧凑策略可配**：默认 `LeastAllocated`（分散热点），可选 `BinPacking`（方便弹性缩容）；
   - **持久化卷亲和**：如果工作区绑定了节点本地卷（非共享存储），重连/重启自动亲和原节点。
3. **故障容错与状态一致性**：
   - 创建实例时采用“先在 DB 预占位配额 -> 调节点创建 -> 失败自动回滚配额与清理残留容器”的两阶段提交；
   - 结合数据面的 Docker Events 推送（或控制面订阅事件流）实时同步沙箱崩溃/OOM/退出状态。

---

## 3. 通用模板引擎（Generic Template Registry）

摒弃绑定单一业务配置结构的做法，采用**声明式、版本化、参数化**的通用模板模型：

### 3.1 模板版本规范（`TemplateVersionSpec`）
- **运行时配置**：`Image`、`Entrypoint`、`DefaultCpu`、`DefaultMemory`、`DefaultTimeout`、`NetworkPolicy`（`Allow`/`Internal`/`Deny` + 后续 `EgressRules`）、`SecurityProfile`（`Standard` / `Strict` / `GVisor`）。
- **声明式端口与预览配置**：
  - `Ports`: `[{ name: "web", port: 5173, protocol: "http", publicPreview: true, authMode: "PlatformSSO" | "SignedUrl" | "Public" }]`
  - 启动后自动生成对应端口的子域名预览入口，无需用户手记端口。
- **参数 Schema（JSON Schema）**：
  - 定义部署时用户或 CI 可填写的参数（如 `GIT_REPO`、`NODE_VERSION`、`APP_ENV`），支持默认值、枚举、必填校验与 `secret: true` 标记（敏感值加密落库、UI 掩码显示）。
- **通用文件与环境变量注入**：
  - 支持 `EnvTemplates` 与 `FileTemplates`（如通过 Handlebars/Scriban 渲染任意配置文件），**通过数据面 `POST /v1/sandboxes/{id}/files/content` 写入容器**，彻底消除控制面与数据面的本地文件系统路径耦合！
- **工作区与持久化策略**：
  - 区分临时工作区、用户持久化卷（按租户/项目隔离）与只读共享卷。

---

## 4. 子域名预览架构（Subdomain Preview Routing）

`OpenSandbox.Server` 已内置 `SubdomainProxyMiddleware` 与 `SignedProxyUrlService` 的子域名签发/鉴权能力（`OpenSandbox:Proxy:SubdomainBaseDomain`），单节点和多节点均可平滑演进：

1. **单节点模式（现已支持）**：
   - 配置泛域名解析 `*.sandbox.corp.internal -> OpenSandbox.Server` + 通配符 TLS 证书。
   - 在 `OpenSandbox.Server` 配置 `OpenSandbox:Proxy:SubdomainBaseDomain = "sandbox.corp.internal"`。
   - `GET /v1/sandboxes/{id}/endpoints/{port}?useServerProxy=true` 直接签发 `https://{port}-{sandboxId}.sandbox.corp.internal/?ose=...&oss=...`。
   - 浏览器访问后自动下发作用域仅限该子域名的 `HttpOnly` 滑动窗口 Cookie，支持任意 SPA 根路径资源、HMR WebSocket 与动态未预发布端口。
2. **多节点平台模式**：
   - 入口 Gateway 收到 `{port}-{sandboxId}.sandbox.corp.internal` 后：
     1. 校验平台 SSO Cookie（或放行签名 URL / 租户访问策略）；
     2. 查询 Redis 路由表 `sandboxId -> node.InternalUrl`（未命中回源 DB）；
     3. 透传请求（含 WebSocket Upgrade）至目标节点的 `OpenSandbox.Server`（或直接转发至 `/v1/sandboxes/{id}/proxy/{port}/...` 并携带节点内网 Token）。
3. **安全隔离**：
   - 每个沙箱拥有独立子域名 Origin（`{port}-{sandboxId}.*`），天然享受浏览器同源策略隔离，防止不同沙箱之间通过 Cookie / `localStorage` 跨站窃取数据。

---

## 5. 多租户治理（Multi-Tenant Governance）

### 5.1 组织与权限模型（RBAC）
- 层级模型：`Organization / Tenant` -> `Project / Workspace` -> `SandboxInstance` / `Template` / `ApiKey`。
- 角色划分：
  - **PlatformAdmin**：管理节点池、全局安全基线、全局配额与系统模板；
  - **TenantAdmin / ProjectOwner**：管理项目成员、项目模板、Scoped API Key、项目级配额与审计；
  - **Developer / Member**：在所属项目配额内创建、使用、预览、终端接入与管理个人/项目沙箱；
  - **Viewer**：只读查看状态、日志与受控预览链接。
- 认证对接团队现有 **OIDC / SAML / LDAP**（如飞书、企微、Keycloak、GitHub Enterprise），避免重复维护本地账号体系。

### 5.2 配额与限流（Quotas & Guardrails）
- **资源配额（按租户 / 项目 / 用户三级可配）**：
  - 最大并发运行沙箱数（`MaxConcurrentSandboxes`）
  - 累计 CPU 核数与内存上限（`MaxTotalCpu`、`MaxTotalMemory`）
  - 单沙箱最大规格上限与最大 TTL（默认自动过期，高权限角色才允许 `NeverExpires`）
  - 空闲自动暂停策略（`IdleAutoPauseMinutes`）与超期自动回收（`AutoArchiveDays`）
- **API 限流与令牌治理**：
  - 租户/项目级 Scoped API Key（支持前缀标识、过期时间、权限范围、即时吊销与审计归属，不再共享全局静态 Token）；
  - 创建速率限制，防止脚本循环打爆节点池。

### 5.3 安全与审计（Security & Auditability）
- **统一安全基线**：节点侧强制开启 `DropAllCapabilities`、`NoNewPrivileges`、`PidsLimit`、`DisableSwap` 与 `AllowedHostVolumeRoots`；面向不可信代码场景按模板自动调度至 `gVisor` / `Kata` 节点。
- **凭证保护**：所有节点 Token、模板 Secret 参数使用 KMS / DataProtection 加密落库，API 响应永不回传明文；后续引入 Egress Proxy 实现密钥代理注入。
- **全链路审计日志**：记录 `Actor`、`TenantId`、`Action`（创建、命令执行、文件读写、终端接入、权限变更）、`TargetId`、`SourceIp`、`Result` 与时间戳，并输出 OpenTelemetry Metrics/Traces 对接 Prometheus + Grafana。

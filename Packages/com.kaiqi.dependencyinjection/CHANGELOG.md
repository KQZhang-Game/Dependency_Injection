# Changelog

## [0.2.0] - 2026-12-13
### Added
- `Bootstrap` 自动挂载，无需手动放入场景（`AfterSceneLoad` 装配，手动挂载仍可用）
- `Injector.DisposeAll()` 退出时释放全部服务（含 Root）
- 使用 `LoadSceneMode.Additive` 加载场景时给出警告
- 基类（含抽象基类）上的 `[Inject]` 字段 / 属性 / 方法支持继承注入，不再被静默跳过
- `InjectExternal` 沿继承链注入，基类上的注入点对容器外创建的对象生效

### Changed
- `IServiceRegistry` 新增 `Unregister` 成员，自定义实现需要补齐（破坏性变更）
- 重复 `[Provide]`、重复 `[Inject]` 构造函数、抽象类上的 `[Provide]` / `[Inject]` 构造函数改为构建期报错（破坏性变更）
- 装配失败时按注册逆序回滚，避免半初始化 Root 被下一轮复用

## [0.1.0] - 2026-11-01
### Added
- 特性驱动装配（`[Provide]` / `[Inject]` / `[ServiceScope]`）
- Kahn 拓扑排序建图、反拓扑序销毁、构建期环检测
- `Scene` / `Root` 双作用域，Root 跨场景复用
- `IServiceReady` 就绪回调、`IDisposableService` 销毁契约
- 构建期校验（宿主缺少构造注入、工厂与构造函数冲突、Root 依赖 Scene、缺少 `[ServiceScope]`）
- 纯 C# 的 `Runtime` 程序集（`noEngineReferences: true`）与 Unity 适配层分离

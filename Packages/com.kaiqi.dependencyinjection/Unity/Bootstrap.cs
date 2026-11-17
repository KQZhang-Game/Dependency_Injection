using System;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DependencyInjection
{
    /// <summary>
    /// DI 引导器：全流程最早执行，持有容器的生命周期。
    ///
    /// - 自身过场景不移除（DontDestroyOnLoad），注册表与依赖图随之跨场景保留；
    /// - 首个场景在 Awake 里初始化（此时场景对象已实例化，可以直接扫描、查找）；
    /// - 之后每次新场景加载完成，先按反拓扑序销毁上一个场景的 Scene 级服务，再为新场景重建；
    /// - Root 级服务跨场景保留，不参与清理。
    ///
    /// 默认自动挂载：进入 Play 时若场景里没有 Bootstrap，会新建一个常驻实例，
    /// 使用者不需要手动往场景里拖。手动挂载时自动逻辑会检测到已有实例并跳过，二者不会重复。
    ///
    /// 新场景中的脚本不要在 Awake 里访问 DI 服务（那时注入还没执行），用注入字段或 Start。
    /// </summary>
    [DefaultExecutionOrder(-10000)]
    public class Bootstrap : MonoBehaviour
    {
        public static Bootstrap Instance { get; private set; }

        /// <summary>容器持有的注册表，业务代码通过它解析服务。</summary>
        public IServiceRegistry Registry { get; private set; }

        /// <summary>
        /// 容器实例。手工创建的对象需要注入时调用 InjectExternal；
        /// 不要直接调用 Initialize / DisposeSceneServices，它们的时机由 Bootstrap 管理。
        /// </summary>
        public Injector Injector { get; private set; }

        private static int initializeCount;

        // 首场景的 sceneLoaded 在 Awake 之后派发，会与 Awake 里的初始化重复；
        // 记录 Bootstrap 所在场景，跳过它自己的那一次回调。
        private Scene initialScene;
        private bool initialSceneEventHandled;

        /// <summary>
        /// 自动挂载：进入 Play 后若场景里没有 Bootstrap，就新建一个常驻对象，
        /// 使用者不必手动把它拖进场景。
        ///
        /// 用 AfterSceneLoad 而不是 BeforeSceneLoad：BeforeSceneLoad 时首个场景的对象还没实例化，
        /// 这时初始化既找不到场景对象，随后首个场景的 sceneLoaded 还会再重建一遍。
        /// AfterSceneLoad 时首个场景已经加载完成；若它的 sceneLoaded 尚未派发，
        /// OnSceneLoaded 里的首场景跳过逻辑也会拦住重复初始化。
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void EnsureBootstrap()
        {
            // 场景里手工挂过：Awake 已完成初始化，不要再建第二个
            if (Instance != null) return;

            var go = new GameObject("[DI] Bootstrap");
            go.AddComponent<Bootstrap>();
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            initialScene = gameObject.scene;   // 必须在 DontDestroyOnLoad 之前取，之后对象会被移到常驻场景
            DontDestroyOnLoad(gameObject);

            var runtime = new UnityRuntimeAdapter();

            // 只扫描直接引用 DependencyInjection 的程序集：写特性就必须引用它，
            // 引用不了的程序集不可能声明 [Provide] / [Inject]，扫了也是白扫。
            var scanSource = new ScannerScanSource(ScannerScanSource.ReferencesDependencyInjection);

            Registry = new ServiceRegistry(runtime);
            Injector = new Injector(Registry, runtime, scanSource);

            // 首个场景：场景对象此时都已实例化，就地完成一次初始化
            Debug.Log($"[DI] Initialize #{++initializeCount}（来源：{nameof(Awake)}）");

            try
            {
                Injector.Initialize();
            }
            catch (Exception e)
            {
                // 装配失败时容器可能残留半初始化的实例，继续运行只会把问题推到更远的地方。
                // 明确报错并销毁自身，让故障停在第一现场。
                Shutdown("首个场景装配失败", e);
                return;
            }

            Debug.Log($"[DI] 扫描 {scanSource.ScannedAssemblyCount} 个程序集 / {scanSource.ScannedTypeCount} 个候选类型（{scanSource.LastScanMilliseconds} ms）");

            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        /// <summary>
        /// 新场景加载完成后统一处理：
        /// 先销毁上一个场景的 Scene 级服务（反拓扑序），再为新场景重建。
        ///
        /// 两步放在同一个回调里，而不是分用 sceneUnloaded / sceneLoaded，
        /// 是为了不依赖「卸载与加载事件谁先触发」——否则可能出现清掉刚创建服务的时序。
        /// </summary>
        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // 只支持 Single：Scene 级服务是全局一张表，Additive 加载时旧场景仍然存在，
            // 这里统一 Dispose + Initialize 会把旧场景正在用的服务一起销毁。
            if (mode == LoadSceneMode.Additive)
            {
                Debug.LogWarning($"[DI] 检测到叠加加载 {scene.name}，框架只支持 Single 模式，本次未重新装配");
                return;
            }

            // 首场景已经在 Awake 里初始化过，这次回调要跳过，否则会重建一遍刚建好的 Scene 级服务
            if (!initialSceneEventHandled && scene.handle == initialScene.handle)
            {
                initialSceneEventHandled = true;
                Debug.Log("[DI] 跳过首场景的 sceneLoaded 回调（该场景已在 Awake 中初始化）");
                return;
            }

            Injector.DisposeSceneServices();
            Debug.Log($"[DI] Initialize #{++initializeCount}（来源：{nameof(OnSceneLoaded)}）");

            try
            {
                Injector.Initialize();
            }
            catch (Exception e)
            {
                // sceneLoaded 是事件回调，异常会被 Unity 吞掉；必须显式处理，
                // 否则游戏会带着一个只装配了一半的容器继续跑。
                Shutdown("新场景装配失败", e);
            }
        }

        /// <summary>
        /// 装配失败后的统一收尾：打出原始异常、断开订阅、销毁自身。
        /// 容器里的服务已由 Injector 回滚，这里不再重复清理。
        /// </summary>
        private void Shutdown(string reason, Exception e)
        {
            Debug.LogError($"[DI] {reason}，容器已销毁，后续不再注入：{e}");

            SceneManager.sceneLoaded -= OnSceneLoaded;

            Instance = null;
            Registry = null;
            Injector = null;

            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;

            if (Instance != this) return;

            // 退出释放：Root 级服务不再有「下一轮复用」的意义，必须一起释放，
            // 否则它的 Dispose 永远不会被调用（过场景只清 Scene 级）。
            Injector.DisposeAll();
            Instance = null;
        }
    }
}

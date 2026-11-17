using System;
using System.Collections.Generic;

namespace DependencyInjection
{
    public class ServiceRegistry : IServiceRegistry
    {
        private readonly Dictionary<Type, object> sceneRegistry = new Dictionary<Type, object>();
        private readonly Dictionary<Type, object> rootRegistry = new Dictionary<Type, object>();
        private readonly IDependencyRuntimeAdapter runtime;

        public ServiceRegistry(IDependencyRuntimeAdapter runtime)
        {
            this.runtime = runtime;
        }
        public void Register(Type type, object instance, E_ServiceType serviceType)
        {
            switch (serviceType)
            {
                case E_ServiceType.Scene:
                    if (sceneRegistry.ContainsKey(type))
                    {
                        runtime.LogWarning($"{type.FullName}服务已存在，将覆盖旧实例");
                    }
                    sceneRegistry[type] = instance;
                    break;
                case E_ServiceType.Root:
                    if (rootRegistry.ContainsKey(type))
                    {
                        runtime.LogWarning($"{type.FullName}服务已存在，将覆盖旧实例");
                    }
                    rootRegistry[type] = instance;
                    break;
                default:
                    throw new Exception("不存在这种类型的服务");
            }
        }
        /// <summary>
        /// 过场景时提供注销方法
        /// </summary>
        public void ClearAllSceneService()
        {
            sceneRegistry.Clear();
        }
        /// <summary>
        /// 移除单个服务。装配失败回滚时使用：只移除本轮写入的键，
        /// 早前轮次成功创建的 Root 服务不受影响。
        /// </summary>
        public void Unregister(Type type, E_ServiceType serviceType)
        {
            switch (serviceType)
            {
                case E_ServiceType.Scene:
                    sceneRegistry.Remove(type);
                    break;
                case E_ServiceType.Root:
                    rootRegistry.Remove(type);
                    break;
                default:
                    throw new Exception("不存在这种类型的服务");
            }
        }
        public bool TryGetValue(Type type, out object instance)
        {
            if (sceneRegistry.TryGetValue(type, out instance))
            {
                return true;
            }
            if (rootRegistry.TryGetValue(type, out instance))
            {
                return true;
            }
            return false;
        }
    }
}

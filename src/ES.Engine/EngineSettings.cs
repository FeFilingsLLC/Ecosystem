using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Registry;
using System;

namespace ES.Engine
{
    public static class EngineSettings
    {
        #region Constants
        // Error messages
        private const string FAILED_LOAD_REGISTRY_MSG = "Failed to load registry from class factory";
        #endregion

        #region Members
        private static IRegistry _loadedRegistry = null;
        #endregion

        #region Properties
        /// <summary>
        /// Loaded registry
        /// </summary>
        private static IRegistry LoadedRegistry
        {
            get
            {
                if (!LoadRegistry())
                    throw new Exception(FAILED_LOAD_REGISTRY_MSG);

                return _loadedRegistry;
            }
        }
        #endregion

        #region Constructor
        static EngineSettings()
        {
            
        }
        #endregion

        #region Methods
        /// <summary>
        /// Attempt to load the registry
        /// </summary>
        private static bool LoadRegistry()
        {
            if (_loadedRegistry != null)
                return true;

            try
            {
                _loadedRegistry = ClassRegistry.GetStaticInstance<IRegistry>();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to load registry in engine settings: { exc.Message }");

                return false;
            }

            return true;
        }
        #endregion
    }
}

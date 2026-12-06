using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.Test.Console
{
    internal static class Utils
    {
        #region Constants
        public const string CONFIG_FILE_NAME = "test.cfg";

        public const string LLM_PROXY_URL = "LLM_PROXY_URL";
        public const string LLM_API_KEY = "LLM_PROXY_API_KEY";
        public const string MODEL_NAME = "LLM_MODEL_NAME";
        public const string SYSTEM_PROMPT = "You are a senior software developer. You can use tools to accomplish your goals, your main focus is goal completion through careful planning and execution";
        #endregion
    }
}

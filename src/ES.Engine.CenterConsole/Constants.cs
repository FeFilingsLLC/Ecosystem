using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole
{
    internal static class Constants
    {
        public const string LLM_PROXY_ADDRESS_KEY = "LLMProxyAddress";
        public const string LLM_PROXY_PORT_KEY = "LLMProxyPort";

        public const string ENGINE_RPC_ADDRESS_KEY  = "ESEngineAddress";
        public const string ENGINE_RPC_PORT_KEY = "ESEnginePort";

        public const string S3_API_KEY_KEY = "S3ApiKey";
        public const string S3_SERVICE_URL = "S3ServiceURL";
        public const string S3_SERVICE_NAME = "S3ServiceName";
        public const string S3_GATEWAY_SECRET = "S3GatewaySecret";

        // AWS credentials for the EC2 manager. They live in this device's settings, never in source: a key in a
        // string literal is inside the APK that ships, and the delivered builds must carry no key material.
        public const string AWS_ACCESS_KEY_KEY = "AwsAccessKey";
        public const string AWS_SECRET_KEY_KEY = "AwsSecretKey";
    }
}

using Microsoft.Extensions.Logging;
using Fe.Core;
using ES.Linux.TestSuite.Tests.Attributes;
using ES.Linux.TestSuite.Tests.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace ES.Linux.TestSuite.Tests.Manager
{
    public class ESTestManager : IESTestManager
    {
        #region Members
        private IDictionary<string, IList<TestMethod>> _testMethods = new Dictionary<string, IList<TestMethod>>();
        #endregion

        #region Properties
        public int TestCount => _testMethods.Count;
        #endregion

        #region Events

        #endregion

        #region Constructor
        public ESTestManager(Assembly testAssembly)
        {
            if (!ExtractTests(testAssembly))
                Logging.Error($"Failed to extract tests from assembly {testAssembly.FullName}");
        }
        #endregion

        #region Methods
        private bool ExtractTests(Assembly assembly)
        {
            try
            {
                foreach (var classes in assembly.GetTypes().Where(x => x.IsClass))
                {
                    foreach (CustomAttributeData att in classes.CustomAttributes)
                    {
                        if (att.AttributeType == typeof(ESTestContainer))
                            SearchContainer(classes);
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while extracting tests", exc);

                return false;
            }

            return true;
        }

        private void SearchContainer(Type? type)
        {
            if (type == null)
                return;

            var att = type.CustomAttributes.Where(x => x.AttributeType == typeof(ESTestContainer)).FirstOrDefault();

            var arg = att?.ConstructorArguments[0].Value;
            string typeKey = arg != null ? arg.ToString() : "No_Name";

            foreach (MethodInfo? method in type.GetMethods())
            {
                if (method.CustomAttributes.Any(x => x.AttributeType == typeof(ESTestCase)))
                {
                    ESTestCase testCase = (ESTestCase)method.GetCustomAttributes(typeof(ESTestCase), true)[0];

                    TestMethod newTest = new TestMethod(() => (bool)method.Invoke(null, null), testCase.TestName);

                    if (_testMethods.ContainsKey(typeKey))
                        _testMethods[typeKey].Add(newTest);
                    else
                    {
                        string containerName = "No_Name";

                        if (att != null)
                            containerName = typeKey;

                        _testMethods[typeKey] = new List<TestMethod>() { newTest };
                    }
                }
            }
        }


        public bool RunTests()
        {
            try
            {
                foreach (string key in _testMethods.Keys)
                {
                    Logging.Info($"Running test container {key}");

                    foreach (TestMethod testMethod in _testMethods[key])
                    {
                        if (!testMethod.ExecuteTests())
                            Logging.Warn($"Test {testMethod.Name} failed execution");
                    }
                }
                
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception running tests", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}

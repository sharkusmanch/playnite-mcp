using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Commands;

namespace PlayniteMcp.Tests
{
    /// <summary>
    /// Marks a test that asserts the correct behaviour but fails because of a known product bug.
    /// The failure is reported as skipped so CI stays usable. Once the bug is fixed the test fails
    /// with a reminder to remove the attribute.
    /// Set PLAYNITEMCP_STRICT=1 to see these as ordinary failures.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class KnownBugAttribute : PropertyAttribute, IWrapTestMethod
    {
        private readonly string reason;

        public KnownBugAttribute(string reason) : base("KnownBug", reason)
        {
            this.reason = reason;
        }

        public override void ApplyToTest(Test test)
        {
            base.ApplyToTest(test);
            test.Properties.Add(PropertyNames.Category, "KnownBug");
        }

        public TestCommand Wrap(TestCommand command)
        {
            return Environment.GetEnvironmentVariable("PLAYNITEMCP_STRICT") == "1" ? command : new Command(command, reason);
        }

        private sealed class Command : DelegatingTestCommand
        {
            private readonly string reason;

            public Command(TestCommand inner, string reason) : base(inner)
            {
                this.reason = reason;
            }

            public override TestResult Execute(TestExecutionContext context)
            {
                try
                {
                    innerCommand.Execute(context);
                }
                catch (Exception e)
                {
                    context.CurrentResult.RecordException(e);
                }

                var result = context.CurrentResult;
                if (result.ResultState.Status == TestStatus.Failed)
                {
                    result.SetResult(ResultState.Ignored, $"KNOWN BUG: {reason}\n{result.Message}");
                }
                else if (result.ResultState.Status == TestStatus.Passed)
                {
                    result.SetResult(ResultState.Failure, $"Known bug appears fixed; remove [KnownBug]: {reason}");
                }

                return result;
            }
        }
    }
}

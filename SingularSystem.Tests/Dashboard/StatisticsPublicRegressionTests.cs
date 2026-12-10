using System.Threading.Tasks;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class StatisticsPublicRegressionTests
    {
        [Fact]
        public async Task Publico_And_Admin_Statistics_Do_Not_Regress_From_Baseline()
        {
            var baselineTests = new StatisticsPublicBaselineTests();
            await baselineTests.Publico_And_Admin_Match_Static_Baseline_Json();
            await baselineTests.Publico_And_Admin_Clock_Dependent_Fields_Match_Seeded_Relative_Dates();
        }
    }
}

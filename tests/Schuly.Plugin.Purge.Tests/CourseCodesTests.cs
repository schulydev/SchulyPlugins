using Schuly.Plugin.Schulware.Services;

namespace Schuly.Plugin.Purge.Tests
{
    public class CourseCodesTests
    {
        [Test]
        [Arguments("TU-BW23a-MüIn", "BW23a")]
        [Arguments("E-IN23a,IB23b,IN23c-ArAr", "IN23a,IB23b,IN23c")]
        [Arguments("ABU-IN23z (ABU)", "IN23z")]
        [Arguments("BM_EN-BH_BMLT25A-JUN", "BH_BMLT25A")]
        [Arguments("Mathematik", "")]
        [Arguments(null, "")]
        public async Task Reads_the_classes_out_of_a_course_code(string? code, string expected)
        {
            await Assert.That(string.Join(',', CourseCodes.ClassNames(code) ?? [])).IsEqualTo(expected);
        }
    }
}

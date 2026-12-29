using SingularSystem.Models.Enums;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SingularSystem.Models.Entities
{
    public class Student_TypeOfDisorder
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid ID { get; set; }

        [ForeignKey(nameof(Student))]
        public Guid StudentID { get; set; }
        public Student Student { get; set; } = null!;

        public TypeOfDisorder Disorder { get; set; } = TypeOfDisorder.None;
    }
}

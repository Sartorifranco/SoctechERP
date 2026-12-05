using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SoctechERP.API.Models
{
    public class ContractorJob
    {
        [Key]
        public Guid Id { get; set; } = Guid.NewGuid();

        public Guid ContractorId { get; set; } // ¿Quién lo hace?
        public Guid ProjectId { get; set; }    // ¿En qué obra?

        public string Description { get; set; } = string.Empty; // Ej: "Instalación eléctrica PB"

        public DateTime StartDate { get; set; } = DateTime.UtcNow;
        public DateTime? EndDate { get; set; }

        // The column keeps two decimals, so anything below 0.01 would be stored as zero or less.
        [Column(TypeName = "decimal(18,2)")]
        [Range(typeof(decimal), "0.01", "9999999999999999.99",
            ParseLimitsInInvariantCulture = true,
            ConvertValueInInvariantCulture = true,
            ErrorMessage = "El monto acordado debe ser mayor a cero.")]
        public decimal AgreedAmount { get; set; } // ¿Cuánto le vamos a pagar?

        public bool IsPaid { get; set; } = false; // ¿Ya se pagó?
    }
}
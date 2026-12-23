locals {
  landing_csp = {
    for environment in ["production", "staging"] : environment => join("; ", [
      "default-src 'self'",
      "script-src 'self'",
      "connect-src 'self'",
      "img-src 'self' data:",
      "style-src 'self'",
      "font-src 'self'",
      "object-src 'none'",
      "base-uri 'self'",
      "form-action 'self'",
      "frame-ancestors 'none'",
    ])
  }
}

variable "staging_landing_csp_report_only" {
  description = "Use report-only during a staging console pass before enforcing the landing policy."
  type        = bool
  default     = false
}

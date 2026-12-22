locals {
  landing_csp = {
    for environment, origin in { production = local.production_web_values.API_BASE, staging = local.staging_web_values.API_BASE } : environment => join("; ", [
      "default-src 'self'",
      "script-src 'self' https://challenges.cloudflare.com",
      "frame-src https://challenges.cloudflare.com",
      "connect-src 'self' ${origin} https://challenges.cloudflare.com",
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
  description = "Use report-only during the staging console and waitlist validation pass before enforcing the landing policy."
  type        = bool
  default     = false
}

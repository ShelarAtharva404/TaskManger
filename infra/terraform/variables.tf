variable "aws_region"   { type = string; default = "us-east-1" }
variable "environment"  { type = string; description = "dev | staging | production" }
variable "project_name" { type = string; default = "taskmanager" }

variable "vpc_cidr" {
  type    = string
  default = "10.0.0.0/16"
}

variable "kubernetes_version" {
  type    = string
  default = "1.31"
}

variable "node_instance_types" {
  type    = list(string)
  default = ["t3.medium"]
}

variable "allowed_cidr_blocks" {
  type        = list(string)
  description = "CIDR blocks allowed to reach EKS API"
  default     = ["0.0.0.0/0"]
}

variable "mongodb_uri" {
  type        = string
  sensitive   = true
  description = "MongoDB Atlas connection string"
}

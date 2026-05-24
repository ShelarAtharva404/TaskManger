## Terraform Infrastructure as Code
## Provisions: VPC, EKS Cluster, IAM, Security Groups, Route53

terraform {
  required_version = ">= 1.9"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 5.0"
    }
    kubernetes = {
      source  = "hashicorp/kubernetes"
      version = "~> 2.0"
    }
    helm = {
      source  = "hashicorp/helm"
      version = "~> 2.0"
    }
    random = {
      source  = "hashicorp/random"
      version = "~> 3.0"
    }
  }

  # Remote state in S3 with DynamoDB locking
  backend "s3" {
    bucket         = "taskmanager-terraform-state"
    key            = "infrastructure/terraform.tfstate"
    region         = "us-east-1"
    encrypt        = true
    dynamodb_table = "taskmanager-terraform-lock"
    # Use AWS SSE-KMS for state encryption
    kms_key_id = "alias/terraform-state"
  }
}

provider "aws" {
  region = var.aws_region

  default_tags {
    tags = {
      Project     = "TaskManager"
      Environment = var.environment
      ManagedBy   = "Terraform"
      Owner       = "DevOps"
    }
  }
}

# ─── Data Sources ─────────────────────────────────────────────────────────────
data "aws_caller_identity" "current" {}
data "aws_availability_zones" "available" { state = "available" }

# ─── VPC ──────────────────────────────────────────────────────────────────────
module "vpc" {
  source  = "terraform-aws-modules/vpc/aws"
  version = "~> 5.0"

  name = "${var.project_name}-${var.environment}-vpc"
  cidr = var.vpc_cidr

  azs             = slice(data.aws_availability_zones.available.names, 0, 3)
  private_subnets = [for i in range(3) : cidrsubnet(var.vpc_cidr, 4, i)]
  public_subnets  = [for i in range(3) : cidrsubnet(var.vpc_cidr, 4, i + 3)]

  enable_nat_gateway     = true
  single_nat_gateway     = var.environment == "dev"
  one_nat_gateway_per_az = var.environment == "production"
  enable_vpn_gateway     = false
  enable_dns_hostnames   = true
  enable_dns_support     = true

  # EKS required tags
  public_subnet_tags = {
    "kubernetes.io/role/elb"                            = "1"
    "kubernetes.io/cluster/${local.cluster_name}"       = "shared"
  }
  private_subnet_tags = {
    "kubernetes.io/role/internal-elb"                   = "1"
    "kubernetes.io/cluster/${local.cluster_name}"       = "shared"
  }

  # VPC Flow Logs to S3 for security/compliance
  enable_flow_log                      = true
  create_flow_log_cloudwatch_log_group = false
  create_flow_log_cloudwatch_iam_role  = false
  flow_log_destination_type            = "s3"
  flow_log_destination_arn             = aws_s3_bucket.flow_logs.arn
}

# ─── EKS Cluster ──────────────────────────────────────────────────────────────
module "eks" {
  source  = "terraform-aws-modules/eks/aws"
  version = "~> 20.0"

  cluster_name    = local.cluster_name
  cluster_version = var.kubernetes_version

  vpc_id                   = module.vpc.vpc_id
  subnet_ids               = module.vpc.private_subnets
  control_plane_subnet_ids = module.vpc.private_subnets

  # Cluster endpoint access
  cluster_endpoint_public_access       = true
  cluster_endpoint_public_access_cidrs = var.allowed_cidr_blocks
  cluster_endpoint_private_access      = true

  # Enable IRSA (IAM Roles for Service Accounts)
  enable_irsa = true

  # Enable cluster creator admin permissions
  enable_cluster_creator_admin_permissions = true

  # EKS Add-ons (managed)
  cluster_addons = {
    coredns = {
      most_recent = true
      configuration_values = jsonencode({
        replicaCount = 2
      })
    }
    kube-proxy        = { most_recent = true }
    vpc-cni           = { most_recent = true }
    aws-ebs-csi-driver = {
      most_recent = true
      service_account_role_arn = module.ebs_csi_driver_irsa.iam_role_arn
    }
  }

  # Node Groups
  eks_managed_node_groups = {
    # General workloads
    main = {
      name            = "main-ng"
      instance_types  = var.node_instance_types
      capacity_type   = "ON_DEMAND"
      ami_type        = "AL2_x86_64"

      min_size     = var.environment == "production" ? 3 : 1
      max_size     = var.environment == "production" ? 10 : 4
      desired_size = var.environment == "production" ? 3 : 2

      disk_size = 50

      labels = {
        role        = "main"
        environment = var.environment
      }

      taints = []

      # Auto Scaling Group tags for Cluster Autoscaler
      tags = {
        "k8s.io/cluster-autoscaler/enabled"              = "true"
        "k8s.io/cluster-autoscaler/${local.cluster_name}" = "owned"
      }
    }

    # Spot instances for cost savings (non-critical workloads)
    spot = {
      name = "spot-ng"
      instance_types = ["t3.medium", "t3.large", "t3a.medium"]
      capacity_type  = "SPOT"
      ami_type       = "AL2_x86_64"

      min_size     = 0
      max_size     = 10
      desired_size = var.environment == "production" ? 2 : 0

      labels = {
        role             = "spot"
        "node-type"      = "spot"
      }

      taints = [
        {
          key    = "spot"
          value  = "true"
          effect = "NO_SCHEDULE"
        }
      ]
    }
  }

  # Security group rules
  node_security_group_additional_rules = {
    ingress_self_all = {
      description = "Node to node all ports/protocols"
      protocol    = "-1"
      from_port   = 0
      to_port     = 0
      type        = "ingress"
      self        = true
    }
  }
}

# ─── AWS Secrets Manager ──────────────────────────────────────────────────────
resource "aws_secretsmanager_secret" "taskmanager" {
  name                    = "${var.project_name}/${var.environment}/secrets"
  description             = "TaskManager application secrets"
  recovery_window_in_days = var.environment == "production" ? 30 : 0

  kms_key_id = aws_kms_key.taskmanager.arn
}

resource "aws_secretsmanager_secret_version" "taskmanager" {
  secret_id = aws_secretsmanager_secret.taskmanager.id
  secret_string = jsonencode({
    mongodb_uri = var.mongodb_uri
    jwt_secret  = random_password.jwt_secret.result
  })
}

resource "random_password" "jwt_secret" {
  length  = 64
  special = true
}

# ─── KMS Key ──────────────────────────────────────────────────────────────────
resource "aws_kms_key" "taskmanager" {
  description             = "TaskManager ${var.environment} KMS key"
  deletion_window_in_days = 30
  enable_key_rotation     = true

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Sid    = "Enable IAM User Permissions"
        Effect = "Allow"
        Principal = { AWS = "arn:aws:iam::${data.aws_caller_identity.current.account_id}:root" }
        Action   = "kms:*"
        Resource = "*"
      }
    ]
  })
}

# ─── S3 for Flow Logs ─────────────────────────────────────────────────────────
resource "aws_s3_bucket" "flow_logs" {
  bucket = "${var.project_name}-${var.environment}-flow-logs-${data.aws_caller_identity.current.account_id}"

  lifecycle {
    prevent_destroy = true
  }
}

resource "aws_s3_bucket_versioning" "flow_logs" {
  bucket = aws_s3_bucket.flow_logs.id
  versioning_configuration { status = "Enabled" }
}

resource "aws_s3_bucket_lifecycle_configuration" "flow_logs" {
  bucket = aws_s3_bucket.flow_logs.id
  rule {
    id     = "expire-old-logs"
    status = "Enabled"
    expiration { days = 90 }
    noncurrent_version_expiration { noncurrent_days = 30 }
  }
}

# ─── Locals ───────────────────────────────────────────────────────────────────
locals {
  cluster_name = "${var.project_name}-${var.environment}-eks"
}

# ─── IRSA for EBS CSI ────────────────────────────────────────────────────────
module "ebs_csi_driver_irsa" {
  source  = "terraform-aws-modules/iam/aws//modules/iam-role-for-service-accounts-eks"
  version = "~> 5.0"

  role_name             = "${local.cluster_name}-ebs-csi-driver"
  attach_ebs_csi_policy = true

  oidc_providers = {
    main = {
      provider_arn               = module.eks.oidc_provider_arn
      namespace_service_accounts = ["kube-system:ebs-csi-controller-sa"]
    }
  }
}

# ─── Outputs ──────────────────────────────────────────────────────────────────
output "cluster_endpoint"          { value = module.eks.cluster_endpoint }
output "cluster_name"              { value = module.eks.cluster_name }
output "cluster_certificate_authority_data" { value = module.eks.cluster_certificate_authority_data; sensitive = true }
output "vpc_id"                    { value = module.vpc.vpc_id }
output "private_subnet_ids"        { value = module.vpc.private_subnets }
output "public_subnet_ids"         { value = module.vpc.public_subnets }

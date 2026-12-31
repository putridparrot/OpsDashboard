using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Aws;

/// <summary>What AWS error text means: AWS service host names and the codes its APIs and SDKs use. Reads text only; never calls AWS.</summary>
public sealed class AwsErrorKnowledge : IErrorKnowledge
{
    private const string Region = @"[a-z]{2}(?:-[a-z]+)+-\d";

    // Hosts that belong to one of your resources, by the shape of the name. The first match wins.
    private static readonly (Regex Host, string Service)[] Hosts =
    [
        (Host($@"(?<name>[a-z0-9-]+)\.(?:cluster-(?:ro-|custom-)?|proxy-)?[a-z0-9]+\.{Region}\.rds\.amazonaws\.com"), "Amazon RDS"),
        (Host($@"(?<name>[a-z0-9-]+)\.(?:cluster-(?:ro-)?)?[a-z0-9]+\.{Region}\.docdb\.amazonaws\.com"), "Amazon DocumentDB"),
        (Host($@"(?<name>[a-z0-9-]+)\.(?:cluster-(?:ro-)?)?[a-z0-9]+\.{Region}\.neptune\.amazonaws\.com"), "Amazon Neptune"),
        (Host(@"(?:(?:master|replica|clustercfg)\.)?(?<name>[a-z0-9-]+)\.(?:[a-z0-9-]+\.)+cache\.amazonaws\.com"), "Amazon ElastiCache"),
        (Host($@"(?:clustercfg\.)?(?<name>[a-z0-9-]+)\.(?:[a-z0-9-]+\.)*memorydb\.{Region}\.amazonaws\.com"), "Amazon MemoryDB"),
        (Host($@"(?<name>[a-z0-9-]+)\.[a-z0-9]+\.{Region}\.redshift(?:-serverless)?\.amazonaws\.com"), "Amazon Redshift"),
        (Host($@"(?<name>.+)\.s3(?:[.-]{Region}|\.dualstack\.{Region}|-accelerate|-website[.-]{Region})?\.amazonaws\.com"), "Amazon S3"),
        (Host($@"s3(?:[.-]{Region}|\.dualstack\.{Region})?\.amazonaws\.com"), "Amazon S3"),
        (Host($@"\d{{12}}\.dkr\.ecr(?:-fips)?\.{Region}\.amazonaws\.com"), "Amazon ECR (container images)"),
        (Host($@"(?<name>[a-z0-9]+)\.execute-api\.{Region}\.amazonaws\.com"), "API Gateway"),
        (Host($@"[a-z0-9]+\.[a-z0-9]+\.{Region}\.eks\.amazonaws\.com"), "EKS API server"),
        (Host($@"(?<name>[a-z0-9-]+)\.(?:{Region}\.elb|elb\.{Region})\.amazonaws\.com"), "Elastic Load Balancing"),
        (Host($@"(?:.+\.)?kafka(?:-serverless)?\.{Region}\.amazonaws\.com"), "Amazon MSK (Kafka)"),
        (Host($@"(?<name>b-[a-z0-9-]+)\.mq\.{Region}\.(?:amazonaws\.com|on\.aws)"), "Amazon MQ"),
        (Host($@"(?<name>[a-z0-9-]+)\.{Region}\.(?:es|aoss)\.amazonaws\.com"), "Amazon OpenSearch"),
        (Host($@"(?<name>fs-[a-z0-9]+)\.efs\.{Region}\.amazonaws\.com"), "Amazon EFS"),
        (Host($@"(?<name>[a-z0-9]+)\.lambda-url\.{Region}\.on\.aws"), "Lambda function URL"),
        (Host(@"(?<name>[a-z0-9]+)\.cloudfront\.net"), "CloudFront"),
        (Host(@"(?<name>[a-z0-9-]+)\.(?:[a-z0-9-]+\.)*elasticbeanstalk\.com"), "Elastic Beanstalk"),
        (Host($@"(?<name>[a-z0-9]+)\.{Region}\.awsapprunner\.com"), "App Runner"),
        (Host($@"(?:.+\.)?{Region}\.compute\.(?:internal|amazonaws\.com)|(?:.+\.)?ec2\.internal|(?:.+\.)?compute-1\.amazonaws\.com"), "EC2 instance"),
    ];

    // The AWS APIs themselves: service.region.amazonaws.com.
    private static readonly Regex Api = Host($@"(?:.+\.)?(?!{Region}\.)(?<api>[a-z0-9-]+)(?:\.{Region})?\.amazonaws\.com");

    private static readonly Dictionary<string, string> Apis = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sqs"] = "Amazon SQS", ["sns"] = "Amazon SNS", ["dynamodb"] = "DynamoDB", ["secretsmanager"] = "Secrets Manager",
        ["ssm"] = "Systems Manager (Parameter Store)", ["kms"] = "AWS KMS", ["lambda"] = "Lambda", ["logs"] = "CloudWatch Logs",
        ["monitoring"] = "CloudWatch", ["sts"] = "AWS STS (sign-in)", ["kinesis"] = "Kinesis", ["firehose"] = "Data Firehose",
        ["events"] = "EventBridge", ["states"] = "Step Functions", ["ecr"] = "Amazon ECR (container images)", ["ec2"] = "Amazon EC2 API",
        ["eks"] = "Amazon EKS API", ["rds"] = "Amazon RDS API", ["cognito-idp"] = "Cognito", ["email"] = "Amazon SES", ["email-smtp"] = "Amazon SES",
        ["bedrock-runtime"] = "Amazon Bedrock", ["xray"] = "AWS X-Ray", ["iam"] = "AWS IAM",
    };

    // What the AWS status page calls each service above.
    private static readonly Dictionary<string, string[]> OnStatusPage = new()
    {
        ["Amazon RDS"] = ["Amazon Relational Database Service"], ["Amazon RDS API"] = ["Amazon Relational Database Service"],
        ["Amazon DocumentDB"] = ["Amazon DocumentDB"], ["Amazon Neptune"] = ["Amazon Neptune"], ["Amazon ElastiCache"] = ["Amazon ElastiCache"],
        ["Amazon MemoryDB"] = ["Amazon MemoryDB for Redis"], ["Amazon Redshift"] = ["Amazon Redshift"], ["Amazon S3"] = ["Amazon Simple Storage Service"],
        ["Amazon ECR (container images)"] = ["Amazon Elastic Container Registry"], ["API Gateway"] = ["Amazon API Gateway"],
        ["EKS API server"] = ["Amazon Elastic Kubernetes Service"], ["Amazon EKS API"] = ["Amazon Elastic Kubernetes Service"],
        ["Elastic Load Balancing"] = ["Amazon Elastic Load Balancing"], ["Amazon MSK (Kafka)"] = ["Amazon Managed Streaming for Apache Kafka"],
        ["Amazon MQ"] = ["Amazon MQ"], ["Amazon OpenSearch"] = ["Amazon OpenSearch Service"], ["Amazon EFS"] = ["Amazon Elastic File System"],
        ["Lambda function URL"] = ["AWS Lambda"], ["Lambda"] = ["AWS Lambda"], ["CloudFront"] = ["Amazon CloudFront"],
        ["Elastic Beanstalk"] = ["AWS Elastic Beanstalk"], ["App Runner"] = ["AWS App Runner"],
        ["EC2 instance"] = ["Amazon Elastic Compute Cloud"], ["Amazon EC2 API"] = ["Amazon Elastic Compute Cloud"],
        ["Amazon SQS"] = ["Amazon Simple Queue Service"], ["Amazon SNS"] = ["Amazon Simple Notification Service"], ["DynamoDB"] = ["Amazon DynamoDB"],
        ["Secrets Manager"] = ["AWS Secrets Manager"], ["Systems Manager (Parameter Store)"] = ["AWS Systems Manager"],
        ["AWS KMS"] = ["AWS Key Management Service"], ["CloudWatch Logs"] = ["Amazon CloudWatch"], ["CloudWatch"] = ["Amazon CloudWatch"],
        ["AWS STS (sign-in)"] = ["AWS Security Token Service"], ["Kinesis"] = ["Amazon Kinesis Data Streams"], ["Data Firehose"] = ["Amazon Data Firehose"],
        ["EventBridge"] = ["Amazon EventBridge"], ["Step Functions"] = ["AWS Step Functions"], ["Cognito"] = ["Amazon Cognito"],
        ["Amazon SES"] = ["Amazon Simple Email Service"], ["Amazon Bedrock"] = ["Amazon Bedrock"], ["AWS X-Ray"] = ["AWS X-Ray"],
        ["AWS IAM"] = ["AWS Identity and Access Management"],
    };

    // Services by what the SDKs call them in exception types: .NET namespaces and class names, and Java packages (v1 and v2). In lower case.
    private static readonly Dictionary<string, string> InSdks = new (string Service, string[] Names)[]
    {
        ("Amazon S3", ["s3"]), ("Amazon SQS", ["sqs"]), ("Amazon SNS", ["simplenotificationservice", "sns"]),
        ("DynamoDB", ["dynamodbv2", "dynamodb"]), ("Secrets Manager", ["secretsmanager"]),
        ("Systems Manager (Parameter Store)", ["simplesystemsmanagement", "ssm"]), ("AWS KMS", ["keymanagementservice", "kms"]),
        ("Lambda", ["lambda"]), ("CloudWatch Logs", ["cloudwatchlogs", "logs"]), ("CloudWatch", ["cloudwatch"]),
        ("AWS STS (sign-in)", ["securitytoken", "securitytokenservice", "sts"]), ("Kinesis", ["kinesis"]), ("Data Firehose", ["kinesisfirehose", "firehose"]),
        ("EventBridge", ["eventbridge"]), ("Step Functions", ["stepfunctions", "sfn"]), ("Amazon ECR (container images)", ["ecr"]),
        ("Amazon EC2 API", ["ec2"]), ("Amazon EKS API", ["eks"]), ("Amazon RDS API", ["rds"]), ("Cognito", ["cognitoidentityprovider", "cognitoidp"]),
        ("Amazon SES", ["simpleemail", "simpleemailv2", "simpleemailservice", "simpleemailservicev2", "ses", "sesv2"]),
        ("Amazon Bedrock", ["bedrockruntime"]), ("AWS X-Ray", ["xray"]), ("AWS IAM", ["identitymanagement", "identitymanagementservice", "iam"]),
    }.SelectMany(s => s.Names.Select(n => (n, s.Service))).ToDictionary(s => s.n, s => s.Service);

    // Amazon.S3.AmazonS3Exception, Amazon.SQS.Model.OverLimitException, software.amazon.awssdk.services.s3.model.S3Exception, or just AmazonS3Exception.
    private static readonly Regex ExceptionType = new(
        @"\bAmazon\.(?<id>\w+)\.(?:Model\.)?\w+Exception\b|\b(?:com\.amazonaws|software\.amazon\.awssdk)\.services\.(?<id>\w+)\.(?:\w+\.)*\w+Exception\b|\b(?:Amazon|AWS)(?<id>\w+)Exception\b");

    private static readonly Regex ServiceFault = new(@"\bservice ?unavailable(?:exception)?\b|\binternal ?(?:server ?|service ?)?(?:error|failure)(?:exception)?\b|status ?code[:= ]*50[0234]\b", RegexOptions.IgnoreCase);

    // A whole label (or s3-eu-west-2), so a region in a resource's own name doesn't count.
    private static readonly Regex InHost = new($@"(?:^|\.)(?:s3-(?:website-)?)?(?<region>{Region})(?=\.)", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);

    // Docs, console and sign-in pages.
    private static readonly string[] Noise = ["aws.amazon.com", "amazon.com", "awsapps.com"];

    public Dependency? Describe(string host, int? port)
    {
        foreach (var (pattern, service) in Hosts)
        {
            if (pattern.Match(host) is { Success: true } m)
                return Found(host, port, service, m.Groups["name"] is { Success: true } name ? name.Value : null);
        }
        return Api.Match(host) is { Success: true } api
            ? Found(host, port, Apis.GetValueOrDefault(api.Groups["api"].Value, "AWS service"), null)
            : null;
    }

    public IEnumerable<ServiceMention> Services(string text)
    {
        var fault = ServiceFault.IsMatch(text);
        return ExceptionType.Matches(text).Select(m => InSdks.GetValueOrDefault(m.Groups["id"].Value.ToLowerInvariant())).OfType<string>().Distinct()
            .Select(service => new ServiceMention(ProviderNames.Aws, service, OnStatusPage.GetValueOrDefault(service, []), fault));
    }

    private static Dependency Found(string host, int? port, string service, string? name) =>
        new(host, port, service) 
        {
            Provider = ProviderNames.Aws,
            ResourceName = name,
            Region = InHost.Match(host) is { Success: true } m ? m.Groups["region"].Value.ToLowerInvariant() : null,
            StatusNames = OnStatusPage.GetValueOrDefault(service, []),
        };

    public bool IsNoise(string host) => Noise.Any(n => host == n || host.EndsWith("." + n, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<KnownError> Known(string text)
    {
        var isAws = Evidence.IsMatch(text);
        return Patterns.Where(p => isAws || !p.NeedsEvidence).SelectMany(p => p.Pattern.Matches(text).Select(p.Explain)).Where(k => k.Meaning.Length > 0);
    }

    /// <summary>Other systems use names such as AccessDenied too, so those only count in text that's plainly about AWS.</summary>
    private static readonly Regex Evidence = new(@"amazonaws|\bAWS|\bAmazon\.|\barn:aws|\bbotocore\b|\bboto3\b|awssdk|\bx-amz", RegexOptions.IgnoreCase);

    private static readonly (Regex Pattern, bool NeedsEvidence, Func<Match, KnownError> Explain)[] Patterns =
    [
        // "User: arn:… is not authorized to perform: sqs:ReceiveMessage on resource: … with an explicit deny in a service control policy"
        (new(@"not authorized to perform:? (?<action>[\w-]+:\w+)(?<rest>[^\n]*)", RegexOptions.IgnoreCase), false, m => Denied(m.Groups["action"].Value, m.Groups["rest"].Value)),

        // Sign-in and credentials.
        (new(@"Unable to locate credentials|NoCredentialProviders|Unable to get IAM security credentials|Failed to resolve AWS credentials|Unable to load credentials from any of the providers", RegexOptions.IgnoreCase), false,
            _ => new("No AWS credentials", "The AWS SDK found no credentials to use: no role is attached to where this runs (EC2, ECS task, EKS service account or Lambda), its metadata service is blocked, or on your own machine there's no signed-in profile.") { Kind = FailureKind.Auth }),
        (new(@"Error loading SSO Token|SSO session (?:associated with this profile )?has expired|aws sso login", RegexOptions.IgnoreCase), false,
            _ => new("AWS SSO sign-in needed", "The AWS SSO sign-in on this machine is missing or has expired: run aws sso login for the profile, then try again.") { Kind = FailureKind.Auth }),
        (new(@"No OpenIDConnect provider found|\bInvalidIdentityToken(?:Exception)?\b", RegexOptions.IgnoreCase), true,
            _ => new("InvalidIdentityToken", "AWS didn't accept the identity token used to take on a role (as EKS service accounts and CI pipelines do): the account has no matching OIDC provider, or the role trusts a different one.") { Kind = FailureKind.Auth }),
        (Code("ExpiredTokenException|ExpiredToken|RequestExpired"), true, m => Explain(m.Value)),
        (Code("UnrecognizedClientException|InvalidClientTokenId|SignatureDoesNotMatch|InvalidSignatureException|RequestTimeTooSkewed"), true, m => Explain(m.Value)),
        (new(@"PAM authentication failed for user", RegexOptions.IgnoreCase), false,
            _ => new("RDS IAM sign-in failed", "The database refused the IAM token: the role lacks rds-db:connect for that database user, the user isn't set up for IAM sign-in, or the token is older than 15 minutes.") { Kind = FailureKind.Auth }),

        // Limits.
        (Code("ThrottlingException|ProvisionedThroughputExceededException|RequestLimitExceeded"), false, m => Explain(m.Value)),
        (Code("Throttling|TooManyRequestsException|SlowDown"), true, m => Explain(m.Value)),
        (new(@"\bRate exceeded\b", RegexOptions.IgnoreCase), true, _ => Explain("Throttling")),
        (Code("ServiceQuotaExceededException|LimitExceededException|VcpuLimitExceeded|InsufficientInstanceCapacity"), true, m => Explain(m.Value)),

        // Lambda.
        (new(@"Task timed out after (?<s>[\d.]+) seconds", RegexOptions.IgnoreCase), false,
            m => new("Lambda timeout", $"The Lambda function hit its time limit ({m.Groups["s"].Value} s) and was stopped. It's waiting on something slow or unreachable (in a VPC, it needs a NAT gateway or VPC endpoint to reach the internet and AWS APIs), or the limit is too low for the work.") { Kind = FailureKind.Timeout }),
        (new(@"Runtime\.(?:ImportModuleError|HandlerNotFound)", RegexOptions.IgnoreCase), false,
            _ => new("Lambda handler not loaded", "Lambda couldn't load the function's code: the handler setting doesn't match the code, or a library is missing from the package or its layers.") { Kind = FailureKind.Config }),

        // Things that don't exist.
        (new(@"\b(?<c>NoSuchBucket|NoSuchKey)(?:Exception)?\b"), true, m => Explain(m.Groups["c"].Value)),
        (Code("PermanentRedirect|ResourceNotFoundException|ParameterNotFound|RepositoryNotFoundException"), true, m => Explain(m.Value)),
        (new(@"AWS\.SimpleQueueService\.NonExistentQueue|\bQueueDoesNotExist(?:Exception)?\b"), false,
            _ => new("QueueDoesNotExist", "That SQS queue doesn't exist in this account and region: a wrong name or region, or it was deleted.") { Kind = FailureKind.NotFound }),

        (Code("ConditionalCheckFailedException"), false, m => Explain(m.Value)),
        (Code("KMSAccessDeniedException|OptInRequired"), true, m => Explain(m.Value)),
        (Code("AccessDeniedException|AccessDenied|UnauthorizedOperation"), true, m => Explain(m.Value)),
    ];

    private static KnownError Denied(string action, string rest) =>
        rest.Contains("service control policy", StringComparison.OrdinalIgnoreCase)
            ? new($"Not allowed: {action}", $"The AWS organisation's service control policy blocks {action} for this account, whatever the role allows. Whoever runs the organisation has to change it.") { Kind = FailureKind.Auth }
            : rest.Contains("explicit deny", StringComparison.OrdinalIgnoreCase)
                ? new($"Not allowed: {action}", $"A policy explicitly denies {action}, and a deny wins over any allow. The message says which kind of policy: look there for the deny and its conditions (network, tags, MFA).") { Kind = FailureKind.Auth }
                : new($"Not allowed: {action}", $"The role or user has no policy that allows {action} on that resource. Add it to the role's policy; for a resource in another account, the resource's own policy must allow it too.") { Kind = FailureKind.Auth };

    private static KnownError Explain(string code) => code switch
    {
        "ExpiredTokenException" or "ExpiredToken" or "RequestExpired" => new(code, "The temporary AWS credentials have expired: the app is holding on to old ones instead of refreshing them, or your own sign-in ran out (aws sso login).") { Kind = FailureKind.Auth },
        "UnrecognizedClientException" or "InvalidClientTokenId" => new(code, "AWS doesn't know that access key: it was deleted or deactivated, it's for another partition (such as China), or its session token is missing.") { Kind = FailureKind.Auth },
        "SignatureDoesNotMatch" or "InvalidSignatureException" => new(code, "The request's signature is wrong: usually a wrong or badly copied secret key, a clock that's off, or a proxy that changed the request on its way.") { Kind = FailureKind.Auth },
        "RequestTimeTooSkewed" => new(code, "The caller's clock is more than 15 minutes off AWS's, so the request was refused: fix the machine's time sync.") { Kind = FailureKind.Auth },
        "AccessDeniedException" or "AccessDenied" or "UnauthorizedOperation" => new(code, "AWS refused: the role or user has no policy allowing this, or another policy denies it (the resource's own, a permissions boundary, the organisation's). For S3, it can also mean the object doesn't exist and the caller may not list the bucket.") { Kind = FailureKind.Auth },
        "KMSAccessDeniedException" => new(code, "The caller may use the resource but not the KMS key that encrypts it: allow kms:Decrypt in both the role's policy and the key's policy.") { Kind = FailureKind.Auth },
        "OptInRequired" => new(code, "The account isn't signed up for that service, or the region isn't enabled for it.") { Kind = FailureKind.Auth },
        "ThrottlingException" or "Throttling" or "RequestLimitExceeded" or "TooManyRequestsException" => new(code, "AWS is limiting how fast this account may call that API. Back off and retry; if it keeps happening, make fewer calls (cache, batch) or ask for a higher quota.") { Kind = FailureKind.Throttled },
        "ProvisionedThroughputExceededException" => new(code, "A DynamoDB table (or Kinesis stream) got more traffic than its capacity, or one partition key is taking most of it. Raise the capacity, use on-demand, or spread the keys.") { Kind = FailureKind.Throttled },
        "SlowDown" => new(code, "S3 is limiting requests to one part of the bucket (a key prefix): back off and retry, or spread the keys over more prefixes.") { Kind = FailureKind.Throttled },
        "ServiceQuotaExceededException" or "LimitExceededException" or "VcpuLimitExceeded" => new(code, "An AWS quota for the account and region is used up: free some, or ask for more in Service Quotas.") { Kind = FailureKind.Capacity },
        "InsufficientInstanceCapacity" => new(code, "AWS has no spare machines of that type in that availability zone just now: try another zone or instance type, or later. It isn't your quota.") { Kind = FailureKind.Capacity },
        "NoSuchBucket" => new(code, "That S3 bucket doesn't exist: a wrong name, the wrong environment's configuration, or it was deleted.") { Kind = FailureKind.NotFound },
        "NoSuchKey" => new(code, "The S3 bucket has no object with that key: a wrong path (keys are case-sensitive), or whatever writes it hasn't run yet.") { Kind = FailureKind.NotFound },
        "PermanentRedirect" => new(code, "The S3 bucket is in another region than the one the client is set to use.") { Kind = FailureKind.Config },
        "ResourceNotFoundException" => new(code, "It doesn't exist in this account and region: a wrong name or region, or it was deleted (a DynamoDB table, secret, function or log group).") { Kind = FailureKind.NotFound },
        "ParameterNotFound" => new(code, "Parameter Store has no parameter with that name in this account and region.") { Kind = FailureKind.NotFound },
        "RepositoryNotFoundException" => new(code, "ECR has no repository with that name in this account and region.") { Kind = FailureKind.NotFound },
        "ConditionalCheckFailedException" => new(code, "A DynamoDB write's condition wasn't met: the item already exists or changed since it was read. Often normal (locks, idempotency) and handled by the app."),
        _ => new(code, ""),
    };

    private static Regex Host(string pattern) => new($"^(?:{pattern})$", RegexOptions.IgnoreCase);

    private static Regex Code(string codes) => new($@"\b(?:{codes})\b");
}

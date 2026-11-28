const { z } = require('zod');

const registerSchema = z.object({
  name: z.string().trim().min(2, 'Name must be at least 2 characters').max(50).optional(),
  email: z.string().trim().email('Please enter a valid email address').max(160),
  password: z.string().min(6, 'Password must be at least 6 characters').max(128)
});

const sendRegisterOtpSchema = z.object({
  name: z.string().trim().min(2, 'Name must be at least 2 characters').max(60),
  email: z.string().trim().email('Please enter a valid email address').max(160),
  password: z.string().min(6, 'Password must be at least 6 characters').max(128),
  ageAndTermsAccepted: z.literal(true, {
    message: 'You must confirm you are 18+ and accept the Terms & Privacy Policy.'
  }),
  marketingOptIn: z.boolean().optional().default(false)
});

const verifyOtpSchema = z.object({
  email: z.string().trim().email('Valid email is required').max(160),
  otp: z.string().trim().regex(/^\d{6}$/, 'OTP must be a 6-digit verification code')
});

const magicVerifySchema = z.object({
  token: z.string().trim().min(16, 'Invalid verification token').max(256),
  email: z.string().trim().email('Valid email is required').max(160),
  type: z.enum(['register', 'reset']).optional()
});

const loginSchema = z.object({
  email: z.string().trim().email('Please enter a valid email address').max(160),
  password: z.string().min(1, 'Password is required').max(128)
});

const adminLoginSchema = z.object({
  id: z.string().trim().min(1).max(160).optional(),
  email: z.string().trim().min(1).max(160).optional(),
  password: z.string().min(1, 'Password is required').max(128)
}).refine((val) => Boolean(val.id || val.email), {
  message: 'Admin ID or Email is required.'
});

const sendResetOtpSchema = z.object({
  email: z.string().trim().email('Valid email address is required').max(160)
});

const verifyResetOtpSchema = z.object({
  email: z.string().trim().email('Valid email address is required').max(160),
  otp: z.string().trim().min(6).max(256).optional(),
  magicToken: z.string().trim().min(16).max(256).optional(),
  resetGrantToken: z.string().trim().min(16).max(256).optional(),
  newPassword: z.string().min(6, 'New password must be at least 6 characters').max(128)
}).refine((val) => Boolean(val.otp || val.magicToken || val.resetGrantToken), {
  message: 'Verification OTP or reset token is required.'
});

const changePasswordSchema = z.object({
  currentPassword: z.string().min(1, 'Current password is required').max(128),
  newPassword: z.string().min(6, 'New password must be at least 6 characters').max(128)
});

const googleAuthSchema = z.object({
  idToken: z.string().trim().min(20, 'Valid Google idToken is required').max(4096).optional(),
  credential: z.string().trim().min(20, 'Valid Google credential is required').max(4096).optional(),
  ageAndTermsAccepted: z.boolean().optional(),
  marketingOptIn: z.boolean().optional().default(false)
}).refine((val) => Boolean(val.idToken || val.credential), {
  message: 'Google ID token (idToken or credential) is required.'
});

const updateProfileSchema = z.object({
  name: z.string().trim().min(2, 'Name must be at least 2 characters').max(60)
});

const deleteAccountSchema = z.object({
  password: z.string().min(1).max(128).optional(),
  otp: z.string().trim().regex(/^\d{6}$/, 'OTP must be 6 digits').optional()
}).refine((val) => Boolean(val.password || val.otp), {
  message: 'Password or 6-digit verification OTP is required to confirm account deletion.'
});

const planCreateOrUpdateSchema = z.object({
  name: z.string().trim().min(2).max(40),
  slug: z.string().trim().min(2).max(40).regex(/^[a-z0-9-]+$/, 'Slug must be lowercase alphanumeric with hyphens'),
  priceINR: z.number().min(0).max(1000000),
  priceUSD: z.number().min(0).max(100000).optional(),
  billingPeriod: z.enum(['monthly', 'yearly', 'lifetime']).default('monthly'),
  dailyDownloadLimit: z.number().int().min(-1).max(1000000),
  monthlyDownloadLimit: z.number().int().min(-1).max(10000000),
  maxVideoQuality: z.enum(['360p', '480p', '720p', '1080p', '1440p', '4K']),
  maxAudioQuality: z.union([z.literal(128), z.literal(192), z.literal(320)]).default(128),
  allowedFormats: z.array(z.string().trim().max(16)).max(20).default(['mp4', 'mp3']),
  playlistDownload: z.boolean().default(false),
  maxPlaylistItems: z.number().int().min(0).max(5000).default(0),
  concurrentDownloads: z.number().int().min(1).max(50).default(1),
  maxFileSizeMB: z.number().int().min(50).max(1048576).default(500),
  speedPriority: z.enum(['standard', 'high', 'ultra']).default('standard'),
  ads: z.boolean().default(false),
  isActive: z.boolean().default(true),
  isPopular: z.boolean().default(false),
  sortOrder: z.number().int().min(0).max(1000).default(0)
});

const couponSchema = z.object({
  code: z.string().trim().min(3).max(20).regex(/^[A-Z0-9_-]+$/, 'Coupon code must be uppercase alphanumeric'),
  discountType: z.enum(['percentage', 'fixed']).default('percentage'),
  discountValue: z.number().positive('Discount value must be greater than zero').max(100000),
  maxUses: z.number().int().positive().max(1000000).default(100),
  expiresAt: z.string().datetime().optional().nullable()
});

const applyCouponSchema = z.object({
  code: z.string().trim().min(2).max(30).optional(),
  couponCode: z.string().trim().min(2).max(30).optional(),
  planId: z.string().trim().min(1).max(64).optional().nullable(),
  billingCycle: z.enum(['monthly', 'yearly', 'annual', 'lifetime']).optional()
}).refine((val) => Boolean(val.code || val.couponCode), {
  message: 'Coupon code is required.'
});

const createOrderSchema = z.object({
  planId: z.string().trim().min(1).max(64).optional(),
  plan: z.string().trim().min(1).max(64).optional(),
  couponCode: z.string().trim().max(30).optional().nullable(),
  billingCycle: z.enum(['monthly', 'yearly', 'annual', 'lifetime']).optional(),
  email: z.string().trim().email().max(160).optional(),
  name: z.string().trim().max(80).optional(),
  ageAndTermsAccepted: z.literal(true, {
    message: 'Checkout requires confirming 18+ age and accepting Terms & Privacy Policy.'
  }),
  marketingOptIn: z.boolean().optional().default(false)
});

const verifyPaymentSchema = z.object({
  razorpay_order_id: z.string().trim().min(5).max(100),
  razorpay_payment_id: z.string().trim().min(5).max(100),
  razorpay_signature: z.string().trim().regex(/^[a-f0-9]{64}$/i, 'Invalid payment signature format'),
  planId: z.string().trim().max(64).optional().nullable(),
  plan: z.string().trim().max(64).optional().nullable(),
  userId: z.string().trim().max(64).optional().nullable(),
  userEmail: z.string().trim().max(160).optional().nullable(),
  method: z.string().trim().max(64).optional()
});

const feedbackSchema = z.object({
  source: z.string().trim().max(40).optional(),
  name: z.string().trim().max(80).optional(),
  email: z.string().trim().email('Invalid email address').max(160).optional().or(z.literal('')),
  type: z.enum(['feedback', 'bug', 'feature', 'support', 'contact']).optional(),
  category: z.string().trim().max(40).optional(),
  subject: z.string().trim().max(150).optional(),
  reasons: z.array(z.string().trim().max(120)).max(20).optional(),
  comment: z.string().trim().max(2000).optional(),
  message: z.string().trim().max(2000).optional(),
  rating: z.coerce.number().int().min(0).max(5).optional(),
  timestamp: z.string().max(64).optional()
}).refine((val) => Boolean(
  (val.comment && val.comment.trim().length > 0) ||
  (val.message && val.message.trim().length > 0) ||
  (Array.isArray(val.reasons) && val.reasons.length > 0) ||
  (Number(val.rating) > 0)
), {
  message: 'Please provide feedback comments, reasons, or a rating.'
});

const appConfigUpdateSchema = z.object({
  latestAppVersion: z.string().trim().max(24).optional(),
  minAllowedVersion: z.string().trim().max(24).optional(),
  forceUpdate: z.boolean().optional(),
  gracePeriodDays: z.number().int().min(0).max(365).optional(),
  downloadUrl: z.string().trim().max(512).optional(),
  chromeWebStoreUrl: z.string().trim().max(512).optional(),
  updateChangelog: z.string().trim().max(2000).optional(),
  silentAutoUpdate: z.boolean().optional(),
  freeDailyLimit: z.number().int().min(0).max(1000).optional(),
  guestDailyLimit: z.number().int().min(0).max(1000).optional(),
  freeMaxQuality: z.enum(['360p', '480p', '720p', '1080p', '1440p', '4K']).optional(),
  guestMaxQuality: z.enum(['360p', '480p', '720p', '1080p', '1440p', '4K']).optional(),
  onQualityExceeded: z.enum(['popup', 'downgrade']).optional(),
  lock4KForVip: z.boolean().optional(),
  vipMonthlyPriceINR: z.number().min(0).max(100000).optional(),
  defaultThreads: z.number().int().min(1).max(256).optional(),
  strictCdnMaxThreads: z.number().int().min(1).max(256).optional(),
  openCdnMaxThreads: z.number().int().min(1).max(256).optional(),
  allowGuestDownloads: z.boolean().optional(),
  guestDailyDownloadLimit: z.number().int().min(0).max(1000).optional(),
  maintenanceMode: z.boolean().optional(),
  maintenanceMessage: z.string().trim().max(500).optional(),
  razorpayEnabled: z.boolean().optional(),
  razorpayKeyId: z.string().trim().max(120).optional(),
  razorpayKeySecret: z.string().trim().max(160).optional(),
  stripeEnabled: z.boolean().optional(),
  stripePublishableKey: z.string().trim().max(160).optional(),
  stripeSecretKey: z.string().trim().max(160).optional(),
  turnstileEnabled: z.boolean().optional(),
  turnstileSiteKey: z.string().trim().max(160).optional(),
  turnstileSecretKey: z.string().trim().max(160).optional()
});

const userPlanOverrideSchema = z.object({
  planId: z.string().trim().max(64).optional().nullable(),
  planSlug: z.string().trim().max(40).optional().nullable(),
  isVip: z.boolean().optional(),
  vipExpiresAt: z.string().max(64).optional().nullable(),
  durationDays: z.coerce.number().int().min(1).max(36500).optional()
});

const userLimitsSchema = z.object({
  customDailyLimit: z.union([z.number().int().min(-1).max(1000000), z.null()]).optional(),
  customMaxQuality: z.enum(['360p', '480p', '720p', '1080p', '1440p', '4K']).nullable().optional()
});

const userBanSchema = z.object({
  isBanned: z.boolean(),
  bannedReason: z.string().trim().max(300).optional().nullable()
});

const refundSchema = z.object({
  paymentId: z.string().trim().max(100).optional(),
  orderId: z.string().trim().max(100).optional(),
  reason: z.string().trim().max(300).optional()
}).refine((val) => Boolean(val.paymentId || val.orderId), {
  message: 'Either paymentId or orderId is required to issue a refund.'
});

const resolveUrlSchema = z.object({
  url: z.string().trim().min(1, 'Target URL is required').max(4096),
  userPermittedConfirmed: z.boolean().optional().default(false)
});

const streamRequestSchema = z.object({
  url: z.string().trim().min(1, 'Target URL is required').max(4096),
  quality: z.string().trim().max(24).default('1080p'),
  audio: z.string().trim().max(4096).optional(),
  userPermittedConfirmed: z.boolean().optional().default(false)
});

const playlistImportSchema = z.object({
  url: z.string().trim().max(4096).optional(),
  title: z.string().trim().max(200).optional(),
  items: z.array(
    z.object({
      title: z.string().trim().max(300).optional(),
      url: z.string().trim().min(1).max(4096),
      thumbnail: z.string().trim().max(2048).optional(),
      duration: z.union([z.string().max(40), z.number()]).optional()
    })
  ).max(500).optional()
});

function validateBody(schema) {
  return (req, res, next) => {
    try {
      req.body = schema.parse(req.body);
      next();
    } catch (err) {
      if (err instanceof z.ZodError) {
        const issues = err.issues || err.errors || [];
        return res.status(400).json({
          success: false,
          code: 'VALIDATION_ERROR',
          message: issues[0]?.message || 'Invalid input data',
          error: issues[0]?.message || 'Invalid input data',
          errors: issues
        });
      }
      return res.status(400).json({ success: false, message: 'Invalid payload' });
    }
  };
}

const planUpdateSchema = planCreateOrUpdateSchema.partial();

const updateProfileSchemaExport = updateProfileSchema;
const deleteAccountSchemaExport = deleteAccountSchema;

const contactSchema = z.object({
  name: z.string().trim().min(2, 'Please enter your name (at least 2 characters)').max(120),
  email: z.string().trim().email('Please provide a valid email address').max(160),
  subject: z.string().trim().min(1).max(100).default('general'),
  message: z.string().trim().min(5, 'Message must be at least 5 characters').max(4000),
  website: z.string().max(200).optional()
});

module.exports = {
  validateBody,
  registerSchema,
  sendRegisterOtpSchema,
  verifyOtpSchema,
  magicVerifySchema,
  loginSchema,
  adminLoginSchema,
  sendResetOtpSchema,
  verifyResetOtpSchema,
  changePasswordSchema,
  googleAuthSchema,
  updateProfileSchema: updateProfileSchemaExport,
  deleteAccountSchema: deleteAccountSchemaExport,
  contactSchema,
  planCreateOrUpdateSchema,
  planUpdateSchema,
  couponSchema,
  applyCouponSchema,
  createOrderSchema,
  verifyPaymentSchema,
  feedbackSchema,
  appConfigUpdateSchema,
  userPlanOverrideSchema,
  userLimitsSchema,
  userBanSchema,
  refundSchema,
  resolveUrlSchema,
  streamRequestSchema,
  playlistImportSchema
};

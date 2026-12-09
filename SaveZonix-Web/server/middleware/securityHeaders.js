const { isProduction, isPrivateMode } = require('../config/env');

/**
 * Lightweight Express security headers middleware (Helmet-equivalent without extra dependency).
 */
function securityHeaders(req, res, next) {
  res.setHeader('X-Content-Type-Options', 'nosniff');
  res.setHeader('X-Frame-Options', 'SAMEORIGIN');
  res.setHeader('Referrer-Policy', 'strict-origin-when-cross-origin');
  res.setHeader('Permissions-Policy', 'camera=(), microphone=(), geolocation=()');
  res.setHeader('X-Permitted-Cross-Domain-Policies', 'none');
  res.setHeader('Cross-Origin-Opener-Policy', 'same-origin-allow-popups');

  if (isPrivateMode()) {
    res.setHeader('X-Robots-Tag', 'noindex, nofollow');
  }

  if (req.path.startsWith('/api')) {
    res.setHeader(
      'Content-Security-Policy',
      "default-src 'self'; media-src 'self' https: blob:; frame-ancestors 'self'; object-src 'none'"
    );
  } else {
    const localConnect = (!isProduction() || process.env.DESKTOP_LOCAL === 'true')
      ? ' http://localhost:5001 ws://localhost:5001'
      : '';
    res.setHeader(
      'Content-Security-Policy',
      `default-src 'self'; script-src 'self' https://checkout.razorpay.com; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' data: https://fonts.gstatic.com; img-src 'self' data: blob: https://*.ytimg.com https://*.googleusercontent.com https://*.ggpht.com https://*.cdninstagram.com https://savezonix.onrender.com; media-src 'self' blob: https://*.googlevideo.com https://*.gvt1.com https://savezonix.onrender.com; connect-src 'self' https://savezonix.onrender.com wss://savezonix.onrender.com https://checkout.razorpay.com https://api.razorpay.com https://lumberjack.razorpay.com${localConnect}; frame-src 'self' https://api.razorpay.com https://checkout.razorpay.com; object-src 'none'; base-uri 'self'; frame-ancestors 'self'`
    );
  }

  if (isProduction()) {
    res.setHeader('Strict-Transport-Security', 'max-age=63072000; includeSubDomains; preload');
  }

  next();
}

module.exports = { securityHeaders };

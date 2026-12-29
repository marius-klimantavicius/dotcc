#ifndef _MATH_H
#define _MATH_H
double lgamma(double value);
double tgamma(double value);

/* dotcc's <math.h> — declares the standard double-precision and explicit
   single-precision ("…f" suffix) function families. The actual
   implementations live in DotCC.Libc.Libc (MathLib.cs) and are inlined
   into every emitted program by Compiler.BuildShell into a CMath
   static class, surfaced via `using static CMath;` — so both
   `sin(double)` and `sin(float)` resolve at the C# overload-resolution
   step. That same overload mechanism is what makes <tgmath.h> work
   without needing C11 _Generic: see tgmath.h. */

/* Math constants. Real C ifdef-gates these under _USE_MATH_DEFINES (on
   MSVC) or always-on (glibc); dotcc just always exposes them. */
#define M_PI    3.14159265358979323846
#define M_E     2.71828182845904523536
#define M_SQRT2 1.41421356237309504880
#define M_LN2   0.6931471805599453
#define M_LN10  2.302585092994046

/* Typed IEEE-754 constant expressions for the selected target ABI. Keeping the
   C types here matters for sizeof, promotions and conditional expressions;
   undeclared identifiers cannot inherit the managed runtime property's type.
   Floating division follows the target's IEC 60559 infinity/quiet-NaN rules. */
#define HUGE_VAL  (1.0 / 0.0)
#define HUGE_VALF (1.0f / 0.0f)
#define HUGE_VALL (1.0L / 0.0L)
#define INFINITY  (1.0f / 0.0f)
#define NAN       (0.0f / 0.0f)

/* Trigonometric. */
double sin(double x);   float sinf(float x);
double cos(double x);   float cosf(float x);
double tan(double x);   float tanf(float x);
double asin(double x);  float asinf(float x);
double acos(double x);  float acosf(float x);
double atan(double x);  float atanf(float x);
double atan2(double y, double x); float atan2f(float y, float x);

/* Hyperbolic. */
double sinh(double x);  float sinhf(float x);
double cosh(double x);  float coshf(float x);
double tanh(double x);  float tanhf(float x);
double asinh(double x); float asinhf(float x);
double acosh(double x); float acoshf(float x);
double atanh(double x); float atanhf(float x);

/* Exponentials and logarithms. */
double exp(double x);   float expf(float x);
double exp2(double x);
double erf(double x);
double erfc(double x);
double expm1(double x); float expm1f(float x);
double log(double x);   float logf(float x);
double log1p(double x); float log1pf(float x);
double log10(double x); float log10f(float x);
double log2(double x);  float log2f(float x);
/* Binary exponent, including subnormal inputs. Exceptional ilogb results
   follow the Linux int ABI selected by this runtime. */
#define FP_ILOGB0 (-2147483647 - 1)
#define FP_ILOGBNAN (-2147483647 - 1)
double logb(double x);
int ilogb(double x);

/* Power and roots. */
double pow(double x, double y); float powf(float x, float y);
double sqrt(double x);  float sqrtf(float x);
double hypot(double x, double y); float hypotf(float x, float y);

/* Mantissa / exponent (C90). frexp writes the exponent through its pointer. */
double frexp(double x, int* exp); float frexpf(float x, int* exp);
double ldexp(double x, int exp);  float ldexpf(float x, int exp);
double modf(double x, double *integral);
double cbrt(double x);  float cbrtf(float x);

/* Rounding (C99). */
double ceil(double x);  float ceilf(float x);
double floor(double x); float floorf(float x);
double round(double x); float roundf(float x);
/* Default nearest/ties-even only: dotcc has no mutable fenv or FP flags. */
double rint(double x); float rintf(float x);
long long llrint(double x);
long lrint(double x); long lrintf(float x);
long long llroundl(long double x);
long lround(double x); long lroundf(float x);
long long llround(double x); long long llroundf(float x);
double trunc(double x); float truncf(float x);

/* Absolute value, remainder, min/max (C99 for fmin/fmax). The `l` variant is
   the 64-bit `long double` dotcc models (= double). */
double fabs(double x);          float fabsf(float x);
long double fabsl(long double x);
double fmod(double x, double y); float fmodf(float x, float y);
double remainder(double x, double y);
double fmin(double x, double y); float fminf(float x, float y);
double fmax(double x, double y); float fmaxf(float x, float y);
double copysign(double x, double y);
float copysignf(float x, float y);
double nextafter(double x, double y);
float nextafterf(float x, float y);
double fma(double x, double y, double z);

/* Classification values follow the Linux header ABI. */
#define FP_NAN 0
#define FP_INFINITE 1
#define FP_ZERO 2
#define FP_SUBNORMAL 3
#define FP_NORMAL 4
int __dotcc_fpclassify_float(float x);
int __dotcc_fpclassify_double(double x);
/* sizeof does not evaluate a floating operand; exactly one selected branch
   evaluates x. Preserve float subnormals instead of first promoting to double. */
#define fpclassify(x) (sizeof(x) == sizeof(float) ? __dotcc_fpclassify_float((float)(x)) : __dotcc_fpclassify_double((double)(x)))

/* Classification (C99). Returns int (non-zero on match) — NOT bool. */
int isnan(double x);
int signbit(double x);
int isinf(double x);
int isfinite(double x);
int isunordered(double x, double y);

#endif
